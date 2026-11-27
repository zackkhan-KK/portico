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
cd "$(dirname "${BASH_SOURCE[0]}")/../../.."
OUT="${EVIDENCE_DIR:-artifacts/w5/w5.2/logs}"   # base proof: EVIDENCE_DIR=artifacts/w5/w5.2/logs-base
mkdir -p "$OUT"
: "${PGHOST:?PGHOST must name the caller's own container}" "${PGPORT:?}" "${PGUSER:?}" "${PGPASSWORD:?}"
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
    *) echo "unknown stage: $stage" >&2; rc=2 ;;
  esac
done
exit "$rc"
