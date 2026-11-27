#!/usr/bin/env bash
# Portico — create the database, apply migrations, seed Lake Forest, run the db test suites.
# Usage:  ./setup.sh            (uses local postgres, database "portico")
#         DB=mydb ./setup.sh
# Connection comes from the standard PG* env vars (PGHOST, PGPORT, PGUSER, PGPASSWORD).
#
# All db/tests suites (see SUITES below) run, each in its OWN database "${DB}_t_<suite>" built
# from the migrations alone (isolation also gets db/seed/000_test_fixture.sql,
# which defines its own 'lakeforest' tenant and so must never share a database
# with db/seed/001_lakeforest.sql; see docs/NOTES.md, item 4). The other suites
# seed their own fixture tenants. Each suite must exit 0 under psql AND print
# exactly its expected number of 'pass' notices; anything else fails the script.
# PORTICO_TESTS_DIR_FOR_SELFTEST overrides the suite directory. It exists only to prove
# the failure path against a doctored copy; setting it prints a warning.
set -euo pipefail
# GUARD (bin/throwaway-guard.sh): this script drops and creates databases (portico and one per suite) and sets the portico_app password on whatever PG* points at. It runs only against
# this machine and only against a cluster marked as a throwaway by whoever created it: `bin/mark-throwaway-cluster.sh` on a Postgres you just started (it refuses a cluster that is
# not fresh, so a developer's own Postgres with other databases cannot be marked: use a throwaway container). No variable overrides it. PGHOST must be set.
. "$(dirname "${BASH_SOURCE[0]}")/bin/throwaway-guard.sh"
throwaway_refuse_unless_loopback
throwaway_refuse_unless_marked
throwaway_refuse_if_unexpected_databases     # this script DROPS databases: not beside one this rig did not make
DB="${DB:-portico}"
throwaway_refuse_unless_db_name "$DB"
TESTS_DIR="db/tests"
if [[ -n "${PORTICO_TESTS_DIR_FOR_SELFTEST:-}" ]]; then
  TESTS_DIR="$PORTICO_TESTS_DIR_FOR_SELFTEST"
  echo "!!! WARNING: PORTICO_TESTS_DIR_FOR_SELFTEST is set; running suites from '$TESTS_DIR', NOT db/tests. Results do not validate the repository. !!!" >&2
fi
PSQL="psql -v ON_ERROR_STOP=1 -q"

# Migrations and database housekeeping run at WARNING so "does not exist, skipping"
# notices do not bury real output. The test runs below keep NOTICE: the suites report
# their passes through it.
recreate() {
  # Each drop is guarded where it happens (bin/throwaway-guard.sh): the cluster is looked at again for databases this rig did not make, an existing database WITHOUT the rig's comment is
  # never dropped, and the one created here carries that comment.
  throwaway_drop_database "$1"
  throwaway_create_database "$1"
}

migrate() {
  for f in db/migrations/*.sql; do echo "    $f"; PGOPTIONS='-c client_min_messages=warning' $PSQL -d "$1" -f "$f"; done
}

# name | file | expected passes | extra seed loaded into the suite's database
SUITES=(
  "isolation|isolation_test.sql|10|db/seed/000_test_fixture.sql"
  "security_003|security_003_test.sql|20|"
  "hardening_005|hardening_005_test.sql|12|"
  "auth_audit_006|auth_audit_006_test.sql|7|"
  "staff_login_007|staff_login_007_test.sql|21|"
  "definer_008|definer_008_test.sql|105|"
  "control_coverage|control_coverage_test.sql|181|"
  "write_split_009|write_split_009_test.sql|77|"
  "export_job|export_job_test.sql|35|"
)

# Registration guard: every *_test.sql in the suite directory must be in SUITES, so a new
# suite cannot sit in db/tests unrun while this script reports green. Checked before
# anything is created.
unregistered=()
for path in "$TESTS_DIR"/*.sql; do
  base="$(basename "$path")"
  if [[ "$base" != *_test.sql ]]; then unregistered+=("$base (not named *_test.sql)"); continue; fi
  found=0
  for entry in "${SUITES[@]}"; do
    IFS='|' read -r _ file _ _ <<< "$entry"
    if [[ "$file" == "$base" ]]; then found=1; break; fi
  done
  if [[ $found -eq 0 ]]; then unregistered+=("$base"); fi
done
if [[ ${#unregistered[@]} -gt 0 ]]; then
  echo "SUITE REGISTRATION FAILED: not listed in SUITES in setup.sh: ${unregistered[*]}" >&2
  exit 1
fi
# The same guard for the CI workflow, bin/status.sh, the Playwright projects and the .NET
# solution (a spec or test project nothing runs).
bin/check-registration.sh

echo "==> creating database $DB"
recreate "$DB"
# A database that tests/E2eProvision may write known passwords into says so, here, and nowhere else: the provisioner reads this
# comment and refuses a database without it. portico_e2e is that database by name; PORTICO_THROWAWAY=1 marks another one the
# operator is creating on purpose. (A variable at the PROVISIONER'S run is not enough: it cannot make a database throwaway.)
if [[ "$DB" == "portico_e2e" || "${PORTICO_THROWAWAY:-}" == "1" ]]; then
  $PSQL -d postgres -c "comment on database \"$DB\" is 'portico:e2e-throwaway'" >/dev/null
  echo "    $DB marked as a throwaway end-to-end database"
fi

echo "==> migrations"
migrate "$DB"

echo "==> seed"
$PSQL -d "$DB" -f db/seed/001_lakeforest.sql
echo "    Lake Forest tenant and both form definitions loaded"

if [[ -n "${PORTICO_APP_PASSWORD:-}" ]]; then
  # Environment provisioning, not schema: 002_rls.sql creates portico_app as NOLOGIN.
  echo "alter role portico_app login password :'pw';" | psql -v ON_ERROR_STOP=1 -q -v pw="$PORTICO_APP_PASSWORD" -d "$DB"
  echo "    portico_app may now log in (password from PORTICO_APP_PASSWORD)"
fi

echo "==> test suites (one database per suite, from migrations)"
failed=0
summary=()
for entry in "${SUITES[@]}"; do
  IFS='|' read -r name file expected extra <<< "$entry"
  tdb="${DB}_t_${name}"
  recreate "$tdb"
  migrate "$tdb" > /dev/null
  if [[ -n "$extra" ]]; then $PSQL -d "$tdb" -f "$extra"; fi

  # No pipe into grep: capture, then judge the exit status and the count separately.
  set +e
  output="$(psql -v ON_ERROR_STOP=1 -d "$tdb" -f "$TESTS_DIR/$file" 2>&1)"
  status=$?
  set -e
  passes="$(grep -c 'NOTICE:  pass  ' <<< "$output" || true)"

  if [[ $status -eq 0 && "$passes" -eq "$expected" ]]; then
    summary+=("$(printf '  %-16s %s/%s  ok' "$name" "$passes" "$expected")")
    throwaway_drop_database "$tdb"
  else
    failed=1
    summary+=("$(printf '  %-16s %s/%s  FAILED (psql exit %s)' "$name" "$passes" "$expected" "$status")")
    echo "---- $name: output (database $tdb kept for inspection) ----" >&2
    grep -E "FAIL|ERROR|pass  " <<< "$output" >&2 || true
  fi
done

# The rollback of 008 is part of the tool: apply everything, run db/rollback/008_down.sql, and
# prove definer_008_test.sql then fails on function ownership. Own database, built fresh.
rdb="${DB}_t_rollback_008"
recreate "$rdb"
set +e
rollback_out="$(db/tests/rollback_008_check.sh "$rdb" 2>&1)"
rollback_status=$?
set -e
if [[ $rollback_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' rollback_008 'down file ok, suite fails on ownership')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' rollback_008 'FAILED')")
  echo "---- rollback_008: output (database $rdb kept for inspection) ----" >&2
  echo "$rollback_out" >&2
fi

# The rollback of 009 is part of the tool: apply everything, run db/rollback/009_down.sql, and
# prove write_split_009_test.sql then fails on [B1]. Own database, built fresh.
rdb9="${DB}_t_rollback_009"
recreate "$rdb9"
set +e
rollback9_out="$(db/tests/rollback_009_check.sh "$rdb9" 2>&1)"
rollback9_status=$?
set -e
if [[ $rollback9_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' rollback_009 'down file ok, suite fails on [B1]')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' rollback_009 'FAILED')")
  echo "---- rollback_009: output (database $rdb9 kept for inspection) ----" >&2
  echo "$rollback9_out" >&2
fi

echo
printf '%s\n' "${summary[@]}"
echo
if [[ $failed -ne 0 ]]; then
  echo "TESTS FAILED: at least one suite did not pass with its exact expected count." >&2
  exit 1
fi
counts=()
for entry in "${SUITES[@]}"; do
  IFS='|' read -r _ _ expected _ <<< "$entry"
  counts+=("$expected/$expected")
done
list="$(IFS=,; echo "${counts[*]}" | sed 's/,/, /g')"
echo "All ${#SUITES[@]} suites passed ($list)."
echo "Done. Connect with: psql -d $DB"
