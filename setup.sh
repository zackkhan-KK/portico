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
DB="${DB:-portico}"
TESTS_DIR="db/tests"
if [[ -n "${PORTICO_TESTS_DIR_FOR_SELFTEST:-}" ]]; then
  TESTS_DIR="$PORTICO_TESTS_DIR_FOR_SELFTEST"
  echo "!!! WARNING: PORTICO_TESTS_DIR_FOR_SELFTEST is set; running suites from '$TESTS_DIR', NOT db/tests. Results do not validate the repository. !!!" >&2
fi
PSQL="psql -v ON_ERROR_STOP=1 -q"

# The two login passwords. They must DIFFER (a leak of one connection string must not be a leak of the other, or the
# portico_auth / portico_app split is decoration), and neither ever goes on a command line: psql reads each from the
# environment with \getenv, so it is not in argv (which every user of the host can read with ps).
# `./setup.sh --check-env` validates this and exits without touching any database (db/tests/setup_env_check.sh).
if [[ -n "${PORTICO_APP_PASSWORD:-}" && -n "${PORTICO_AUTH_PASSWORD:-}" && "$PORTICO_APP_PASSWORD" == "$PORTICO_AUTH_PASSWORD" ]]; then
  echo "REFUSING: PORTICO_AUTH_PASSWORD equals PORTICO_APP_PASSWORD. The two logins must use different passwords, held by different secrets." >&2
  exit 2
fi
for pair in "APP:${PORTICO_APP_PASSWORD:-}" "AUTH:${PORTICO_AUTH_PASSWORD:-}"; do
  if [[ -n "${PORTICO_SCANNER_PASSWORD:-}" && -n "${pair#*:}" && "${pair#*:}" == "$PORTICO_SCANNER_PASSWORD" ]]; then
    echo "REFUSING: PORTICO_SCANNER_PASSWORD equals PORTICO_${pair%%:*}_PASSWORD. The three logins must use different passwords, held by different secrets." >&2
    exit 2
  fi
done
if [[ -z "${PORTICO_SCANNER_PASSWORD:-}" ]]; then
  echo "WARNING: PORTICO_SCANNER_PASSWORD is not set. portico_scanner stays NOLOGIN, so documents are never scanned (they stay pending and blocked) and the sweep does not run: the API refuses to start without ConnectionStrings:Scanner." >&2
fi
if [[ -z "${PORTICO_AUTH_PASSWORD:-}" ]]; then
  echo "WARNING: PORTICO_AUTH_PASSWORD is not set. portico_auth stays NOLOGIN, so sign-in cannot work: the API refuses to start without ConnectionStrings:Auth." >&2
fi
export PORTICO_APP_PASSWORD PORTICO_AUTH_PASSWORD PORTICO_SCANNER_PASSWORD 2>/dev/null || true
if [[ "${1:-}" == "--check-env" ]]; then echo "environment ok"; exit 0; fi

# Migrations and database housekeeping run at WARNING so "does not exist, skipping"
# notices do not bury real output. The test runs below keep NOTICE: the suites report
# their passes through it.
recreate() {
  PGOPTIONS='-c client_min_messages=warning' psql -q -c "drop database if exists $1;" postgres
  PGOPTIONS='-c client_min_messages=warning' psql -q -c "create database $1;" postgres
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
  "sessions_010|sessions_010_test.sql|189|"
  "control_coverage|control_coverage_test.sql|187|"
  "write_split_009|write_split_009_test.sql|77|"
  "submit_v2_011|submit_v2_011_test.sql|187|"
  "export_job|export_job_test.sql|122|"
  "export_worker_013|export_worker_013_test.sql|106|"
  "export_retention_013|export_retention_013_test.sql|41|"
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

echo "==> migrations"
migrate "$DB"

echo "==> seed"
$PSQL -d "$DB" -f db/seed/001_lakeforest.sql
echo "    Lake Forest tenant and both form definitions loaded"

if [[ -n "${PORTICO_APP_PASSWORD:-}" ]]; then
  # Environment provisioning, not schema: 002_rls.sql creates portico_app as NOLOGIN.
  printf '%s\n' '\getenv pw PORTICO_APP_PASSWORD' "alter role portico_app login password :'pw';" | psql -v ON_ERROR_STOP=1 -q -d "$DB"
  echo "    portico_app may now log in (password from PORTICO_APP_PASSWORD)"
fi
if [[ -n "${PORTICO_AUTH_PASSWORD:-}" ]]; then
  # 010 creates portico_auth as NOLOGIN. It is the login-only role behind ConnectionStrings:Auth: no table
  # privileges, and the only role that may execute session_create and token_issue. Use a DIFFERENT password
  # from portico_app's, held by a different secret, so a leak of one connection string does not mint sessions.
  printf '%s\n' '\getenv pw PORTICO_AUTH_PASSWORD' "alter role portico_auth login password :'pw';" | psql -v ON_ERROR_STOP=1 -q -d "$DB"
  echo "    portico_auth may now log in (password from PORTICO_AUTH_PASSWORD)"
fi
if [[ -n "${PORTICO_SCANNER_PASSWORD:-}" ]]; then
  # 011 creates portico_scanner as NOLOGIN. It is the login behind ConnectionStrings:Scanner: no table privilege, and the only role
  # that may record a scan verdict or run the sweep. A DIFFERENT password from the other two logins.
  printf '%s\n' '\getenv pw PORTICO_SCANNER_PASSWORD' "alter role portico_scanner login password :'pw';" | psql -v ON_ERROR_STOP=1 -q -d "$DB"
  echo "    portico_scanner may now log in (password from PORTICO_SCANNER_PASSWORD)"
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
    psql -q -c "drop database if exists $tdb;" postgres
  else
    failed=1
    summary+=("$(printf '  %-16s %s/%s  FAILED (psql exit %s)' "$name" "$passes" "$expected" "$status")")
    # A suite that dies midway leaves its cc_* helper functions behind, and some of them can write past
    # row-level security (control_coverage_test.sql says so). The database is kept for inspection, so it must
    # not keep them: remove every cc_* function from it before leaving it around.
    psql -q -d "$tdb" -v ON_ERROR_STOP=0 <<'SQL' || true
do $cleanup$
declare f regprocedure;
begin
  for f in select p.oid::regprocedure from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 'cc\_%' loop
    execute format('drop function if exists %s', f);
  end loop;
end $cleanup$;
SQL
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

# The rollback of 011 is part of the tool: apply everything, run db/rollback/011_down.sql, and prove
# submit_v2_011_test.sql then fails on [A1]. Own database, built fresh.
rdb11="${DB}_t_rollback_011"
recreate "$rdb11"
set +e
rollback11_out="$(db/tests/rollback_011_check.sh "$rdb11" 2>&1)"
rollback11_status=$?
set -e
if [[ $rollback11_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' rollback_011 'down file ok, suite fails on [A1]')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' rollback_011 'FAILED')")
  echo "---- rollback_011: output (database $rdb11 kept for inspection) ----" >&2
  echo "$rollback11_out" >&2
fi

# The rollback of 010 (with 990) is part of the tool: migrate to 009 and snapshot, apply the rest of the chain TWICE
# (suite green), run 990_down and 010_down twice, require the snapshot to be IDENTICAL (grants, EXECUTE lists, audit
# policies) and portico_auth to hold nothing, then re-apply and require the suite green again. Own database, fresh.
rdb10="${DB}_t_rollback_010"
recreate "$rdb10"
set +e
rollback10_out="$(db/tests/rollback_010_check.sh "$rdb10" 2>&1)"
rollback10_status=$?
set -e
if [[ $rollback10_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' rollback_010 'restores the pre-010 state exactly; chain applies twice')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' rollback_010 'FAILED')")
  echo "---- rollback_010: output (database $rdb10 kept for inspection) ----" >&2
  echo "$rollback10_out" >&2
fi

# 990 with portico_scanner PRESENT (db/tests/grants_990_scanner_check.sh): the whole chain and 990 three times, on a cluster where a later
# migration has already created the role, and the role left holding exactly its pinned seventeen. Own database; the role is cluster-wide, so this is a
# shell check run sequentially, not a suite.
gdb="${DB}_t_grants_990"
recreate "$gdb"
set +e
g990_out="$(db/tests/grants_990_scanner_check.sh "$gdb" 2>&1)"
g990_status=$?
set -e
if [[ $g990_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' grants_990 'applies three times with portico_scanner present; exactly its pinned seventeen')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' grants_990 'FAILED')")
  echo "---- grants_990: output (database $gdb kept for inspection) ----" >&2
  echo "$g990_out" >&2
fi

# Rollback of 012 (db/tests/rollback_012_check.sh): the chain before 012, then 012 and 990 twice (export suite green), 012_down twice,
# a snapshot of export_job's grants, columns, constraints and functions IDENTICAL to the one before, then re-apply and green again.
rdb12="${DB}_t_rollback_012"
recreate "$rdb12"
set +e
rollback12_out="$(db/tests/rollback_012_check.sh "$rdb12" 2>&1)"
rollback12_status=$?
set -e
if [[ $rollback12_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' rollback_012 'restores the pre-012 export_job exactly; 012 re-applies')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' rollback_012 'FAILED')")
  echo "---- rollback_012: output (database $rdb12 kept for inspection) ----" >&2
  echo "$rollback12_out" >&2
fi

# 012 on a database with LEGACY export rows, and two concurrent requests (db/tests/export_legacy_and_concurrency_check.sh). Own database.
edb="${DB}_t_export_012"
recreate "$edb"
set +e
export012_out="$(db/tests/export_legacy_and_concurrency_check.sh "$edb" 2>&1)"
export012_status=$?
set -e
if [[ $export012_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' export_012 'legacy rows cleaned once; two sessions get one job')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' export_012 'FAILED')")
  echo "---- export_012: output (database $edb kept for inspection) ----" >&2
  echo "$export012_out" >&2
fi

# Rollback of 013 (db/tests/rollback_013_check.sh): the chain before 013, then 013 and 990 twice (worker suite green), 013_down twice, a snapshot of the definer's grants,
# the export_job policies, the worker functions and the pin IDENTICAL to the one before, then re-apply and green again.
rdb13="${DB}_t_rollback_013"
recreate "$rdb13"
set +e
rollback13_out="$(db/tests/rollback_013_check.sh "$rdb13" 2>&1)"
rollback13_status=$?
set -e
if [[ $rollback13_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' rollback_013 'restores the pre-013 state exactly; 013 re-applies')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' rollback_013 'FAILED')")
  echo "---- rollback_013: output (database $rdb13 kept for inspection) ----" >&2
  echo "$rollback13_out" >&2
fi

# 013 with TWO SESSIONS (db/tests/export_worker_013_check.sh): a locked job is skipped, never claimed twice; a cap of 1 holds with the first job completed between two requests.
wdb="${DB}_t_export_013"
recreate "$wdb"
set +e
export013_out="$(db/tests/export_worker_013_check.sh "$wdb" 2>&1)"
export013_status=$?
set -e
if [[ $export013_status -eq 0 ]]; then
  summary+=("$(printf '  %-16s %s' export_013 'one claim per job (queued and expired); the cap holds across a completion')")
else
  failed=1
  summary+=("$(printf '  %-16s %s' export_013 'FAILED')")
  echo "---- export_013: output (database $wdb kept for inspection) ----" >&2
  echo "$export013_out" >&2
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
