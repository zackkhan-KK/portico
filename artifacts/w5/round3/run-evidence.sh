#!/usr/bin/env bash
# Generates the W5.1 round 3 evidence logs. NOTHING in them is typed by hand.
#
#   artifacts/w5/round3/run-evidence.sh <label> [<step> ...]        (no steps: all of them)
#
# Every log is artifacts/w5/round3/<label>-<step>.log and its FIRST line is the full `git rev-parse HEAD`. The script REFUSES to run unless
# src/, tests/, db/, api/, setup.sh, bin/ and .github/ are exactly what HEAD has (no tracked change, no untracked file there), so the stamp
# names the tree that was tested. `pipefail` is on: a failing command inside a log's pipeline is a failing step.
#
# Steps (each in its own scratch databases, dropped at the end):
#   suite           every migration, then db/tests/export_job_test.sql strictly (and, if it fails, again without stopping at the first failure,
#                   so EVERY failing assertion is listed)
#   legacy          db/tests/export_legacy_and_concurrency_check.sh (legacy rows, two sessions, the deterministic open-cap race, the cap-1 race)
#   unique-red      the same check against a 012 whose unique index is a plain index: it MUST fail, on the two-session wait
#   rollback        db/tests/rollback_012_check.sh (down is idempotent and exact; the cleanup re-runs)
#   deficient       db/tests/rollback_012_deficient_check.sh (the rollback check goes red against a down that forgets its pin rows, naming only them)
#   mutants         db/tests/export_012_mutants.sh: every 012 body mutant, each killed by ITS NAMED assertion; the patches are written under
#                   artifacts/w5/round3/mutant-patches/
#   dotnet-exports  the export API tests (StaffExportsTests, ExportStoreTests, ExportRefusalMappingTests)
#   api-mutants     artifacts/w5/round3/run-api-mutants.sh: the API mutants as sha256-checked patches, each killed by its named test
#   dotnet-full     the whole dotnet suite, forward;  dotnet-reverse  the same with PORTICO_TEST_ORDER=reverse
#
# Needs: a PostgreSQL 16 superuser reachable through the standard PG* variables, e.g. a throwaway container
#   docker run -d --rm --name portico-w51-pg -p 127.0.0.1:55476:5432 -e POSTGRES_PASSWORD=pw postgres:16-alpine
#   PGHOST=127.0.0.1 PGPORT=55476 PGUSER=postgres PGPASSWORD=pw artifacts/w5/round3/run-evidence.sh <label>
# and, for the dotnet steps, the Docker socket (Testcontainers). Run it OUTSIDE a restrictive sandbox (README.md says why). Exit status: the number
# of steps that FAILED. A red run is expected to fail some steps; the label says which kind of run it is.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
label="${1:?usage: run-evidence.sh <label> [<step> ...]}"
shift
steps=("$@")
[ ${#steps[@]} -eq 0 ] && steps=(suite legacy unique-red rollback deficient mutants dotnet-exports api-mutants dotnet-full dotnet-reverse)

paths=(src tests db api setup.sh bin .github)
if ! git diff --quiet HEAD -- "${paths[@]}" || [ -n "$(git ls-files --others --exclude-standard -- "${paths[@]}")" ]; then
  echo "REFUSING: ${paths[*]} differ from HEAD (commit first, so the HEAD stamp names what was tested)." >&2
  exit 3
fi
psql -X -At -c 'select 1' postgres > /dev/null 2>&1 || { echo "REFUSING: no PostgreSQL superuser reachable through the PG* variables (see the header)." >&2; exit 4; }

out=artifacts/w5/round3
PFX="r3$(date +%s)"
tmp="$(mktemp -d)"
quiet() { PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 "$@" > /dev/null; }
mkdb() { psql -X -q -c "create database $1" postgres; }
dropdb_() { psql -X -q -c "drop database if exists $1" postgres > /dev/null 2>&1; }

migrate() {   # <db>: every migration, in order
  local f
  for f in db/migrations/*.sql; do quiet -d "$1" -f "$f" || { echo "migration $f failed"; return 9; }; done
}

step_suite() {
  local db="${PFX}_suite" res rc passes
  mkdb "$db" || return 8
  migrate "$db" || return 9
  res="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f db/tests/export_job_test.sql 2>&1)"; rc=$?
  passes="$(grep -c 'NOTICE:  pass  ' <<< "$res")"
  echo "export_job_test.sql, strict: exit=$rc passes=$passes"
  if [ $rc -ne 0 ]; then
    echo "--- first failure: $(grep -m1 -E 'FAIL|ERROR' <<< "$res")"
    sed 's/^\\set ON_ERROR_STOP on/\\set ON_ERROR_STOP off/' db/tests/export_job_test.sql > "$tmp/relaxed.sql"
    res="$(psql -X -d "$db" -f "$tmp/relaxed.sql" 2>&1)"
    echo "--- every failing assertion (the suite run again without stopping at the first): passes=$(grep -c 'NOTICE:  pass  ' <<< "$res") fails=$(grep -c 'FAIL' <<< "$res")"
    grep -E 'FAIL' <<< "$res" | sed 's/^psql:[^ ]* //' | cut -c1-230
  fi
  dropdb_ "$db"
  return $rc
}

step_legacy() {
  local db="${PFX}_legacy" rc
  mkdb "$db" || return 8
  db/tests/export_legacy_and_concurrency_check.sh "$db"; rc=$?
  dropdb_ "$db"; dropdb_ "${db}_multi"
  return $rc
}

step_unique_red() {
  # The two-session check against a 012 whose partial unique index is a plain index: it MUST fail, and on the wait (B is never seen waiting).
  local db="${PFX}_uniq" mut="$tmp/uniq" rc
  mkdir -p "$mut"; cp db/migrations/*.sql "$mut/"
  python3 -I - "$mut/012_export.sql" <<'PY' || return 7
import sys
p = sys.argv[1]
s = open(p).read()
old = 'create unique index if not exists export_job_one_open_full_csv'
assert old in s
open(p, 'w').write(s.replace(old, 'create index if not exists export_job_one_open_full_csv', 1))
PY
  diff -u db/migrations/012_export.sql "$mut/012_export.sql"
  mkdb "$db" || return 8
  MIGRATIONS_DIR="$mut" db/tests/export_legacy_and_concurrency_check.sh "$db"; rc=$?
  dropdb_ "$db"; dropdb_ "${db}_multi"
  echo "check exit=$rc (a RED check is the evidence: the mutant must make it fail)"
  [ $rc -ne 0 ]
}

step_rollback() {
  local db="${PFX}_rb" rc
  mkdb "$db" || return 8
  db/tests/rollback_012_check.sh "$db"; rc=$?
  dropdb_ "$db"
  return $rc
}

step_deficient() { db/tests/rollback_012_deficient_check.sh "${PFX}_def"; }

step_mutants() { db/tests/export_012_mutants.sh "${PFX}_mu" "$out/mutant-patches"; }

build() { dotnet build tests/Portico.Api.Tests -v q 2>&1 | tail -3; }
step_dotnet_exports() { build; dotnet test tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s --filter "FullyQualifiedName~StaffExportsTests|FullyQualifiedName~ExportStoreTests|FullyQualifiedName~ExportRefusalMappingTests" 2>&1; }
step_dotnet_full() { build; dotnet test tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s 2>&1; }
step_dotnet_reverse() { build; PORTICO_TEST_ORDER=reverse dotnet test tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s 2>&1; }
step_api_mutants() { "$out/run-api-mutants.sh"; }

failed=0
for step in "${steps[@]}"; do
  fn="step_${step//-/_}"
  if ! declare -F "$fn" > /dev/null; then echo "unknown step: $step" >&2; failed=$((failed + 1)); continue; fi
  log="$out/$label-$step.log"
  { git rev-parse HEAD; echo "# step: $step   label: $label   $(date -u +%Y-%m-%dT%H:%M:%SZ)"; "$fn"; echo "# step exit: $?"; } > "$log" 2>&1
  rc="$(tail -n 1 "$log" | sed 's/^# step exit: //')"
  summary="$(grep -E '^(Passed|Failed)!|export_job_test.sql, strict|^export_012|^rollback_012|^export_012_mutants|CHECK FAILED|MUTANTS FAILED' "$log" | tail -n 2 | tr '\n' ' ')"
  echo "$step: exit $rc  $summary"
  [ "$rc" = 0 ] || failed=$((failed + 1))
done
exit "$failed"
