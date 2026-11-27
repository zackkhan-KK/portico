#!/usr/bin/env bash
# W5.2 evidence runner. Every log under artifacts/w5/w5.2/logs/ is written by this script and its FIRST LINE is `git rev-parse HEAD`.
# Never hand-edit a log.
#
#   artifacts/w5/w5.2/run-evidence.sh <stage> [stage ...]
#
# Needs: a throwaway PostgreSQL the caller started with `docker run --rm` (PGHOST, PGPORT, PGUSER, PGPASSWORD in the environment, superuser),
# and docker for the Testcontainers PostgreSQL the dotnet tests start for themselves.
#
# Stages
#   setup1 setup2     ./setup.sh, run twice in a row against the same cluster (the second run is the "migrate twice" proof)
#   gate              db/tests/mutation_gate.sh --require-full
#   dotnet            dotnet test Portico.slnx (the whole solution)
#   dotnet-exports    the export worker and export API tests only (fast loop; not a substitute for `dotnet`)
#   suite             the 013 suite alone, then the 013 shell checks
set -uo pipefail
# TREE: run the stages against another checkout (a proof worktree at an exact commit) with THIS script; the first line of every log is that tree's HEAD.
cd "${TREE:-$(dirname "${BASH_SOURCE[0]}")/../../..}"
SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT="${EVIDENCE_DIR:-artifacts/w5/w5.2/logs}"   # base proof: EVIDENCE_DIR=artifacts/w5/w5.2/logs-base
mkdir -p "$OUT"
: "${PGHOST:?PGHOST must name your own container}" "${PGPORT:?}" "${PGUSER:?}" "${PGPASSWORD:?}"
export PORTICO_APP_PASSWORD="${PORTICO_APP_PASSWORD:-w52-app-pw-1}" PORTICO_AUTH_PASSWORD="${PORTICO_AUTH_PASSWORD:-w52-auth-pw-2}" PORTICO_SCANNER_PASSWORD="${PORTICO_SCANNER_PASSWORD:-w52-scan-pw-3}"

run() {   # run <stage> <command...>: log = HEAD, the command, its output, its exit code
  local stage="$1"; shift
  local log="$OUT/$stage.log"
  { git rev-parse HEAD; echo "\$ $*"; echo "pgserver: $PGHOST:$PGPORT"; "$@"; echo "exit: $?"; } > "$log" 2>&1
  tail -n 1 "$log"
  grep -q '^exit: 0$' "$log"
}

rc=0
for stage in "$@"; do
  case "$stage" in
    setup1)  DB=w52_base1 run setup1 ./setup.sh || rc=1 ;;
    setup2)  DB=w52_base1 run setup2 ./setup.sh || rc=1 ;;
    gate)    run gate db/tests/mutation_gate.sh --require-full --out-root "$OUT/gate-out" || rc=1 ;;
    dotnet)  run dotnet dotnet test Portico.slnx -nologo || rc=1 ;;
    dotnet-exports) run dotnet-exports dotnet test tests/Portico.Api.Tests -nologo --filter "FullyQualifiedName~Export" || rc=1 ;;
    suite)   DB=w52_suite run suite ./setup.sh || rc=1 ;;
    suite013)      TS="$(date +%s)"; (cd "${TREE:-.}" && run suite013 "$SELF/run-013-suite.sh" "w52_s013_$TS") || rc=1 ;;
    suite-retention) TS="$(date +%s)"; (cd "${TREE:-.}" && run suite-retention "$SELF/run-013-suite.sh" "w53_ret_$TS" db/tests/export_retention_013_test.sql) || rc=1 ;;
    dotnet-retention) run dotnet-retention dotnet test tests/Portico.Api.Tests -nologo --filter "FullyQualifiedName~ExportRetentionTests|FullyQualifiedName~ArchitectureTests" || rc=1 ;;
    explain)       TS="$(date +%s)"; run explain "$SELF/explain-pages.sh" "w52_ex_$TS" || rc=1 ;;
    mutants013)    TS="$(date +%s)"; run mutants013 db/tests/export_013_mutants.sh "w52_m13_$TS" "$OUT/mutants013-patches" || rc=1 ;;
    mutants012)    TS="$(date +%s)"; run mutants012 db/tests/export_012_mutants.sh "w52_m12_$TS" "$OUT/mutants012-patches" || rc=1 ;;
    deficient012)  TS="$(date +%s)"; run deficient012 db/tests/rollback_012_deficient_check.sh "w52_d12_$TS" || rc=1 ;;
    regcheck)      run regcheck bin/check-registration.sh || rc=1 ;;
    app-mutants)   run app-mutants "$SELF/run-app-mutants.sh" || rc=1 ;;
    dotnet-worker) run dotnet-worker dotnet test tests/Portico.Api.Tests -nologo --filter "FullyQualifiedName~ExportWorkerTests|FullyQualifiedName~ExportCsvTests" || rc=1 ;;
    checks013)     TS="$(date +%s)"
                   run checks013 bash -c "psql -X -q -c 'create database w52_c013_$TS' postgres && db/tests/export_worker_013_check.sh w52_c013_$TS && psql -X -q -c 'create database w52_r013_$TS' postgres && db/tests/rollback_013_check.sh w52_r013_$TS" || rc=1 ;;
    *) echo "unknown stage: $stage" >&2; rc=2 ;;
  esac
done
exit "$rc"
