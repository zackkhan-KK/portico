#!/usr/bin/env bash
# dotnet tests for the TOTP replay fix. Testcontainers starts (and removes) its own Postgres; no other container is touched.
#
#   artifacts/w4/totp-replay-on-010/scripts/dotnet-run.sh <log file> [dotnet test --filter expression]
#
# The log's first line is the head SHA. No filter = the whole suite. Exits with dotnet's exit code, so a red run is a non-zero exit.
# Logs are written only by this script; never edit one by hand.
set -uo pipefail
LOG="${1:?log file}"; FILTER="${2:-}"
cd "$(git rev-parse --show-toplevel)" || exit 2
mkdir -p "$(dirname "$LOG")"
status=0
{
  git rev-parse HEAD
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
  echo "filter: ${FILTER:-<none: whole suite>}"
  echo "test order: ${PORTICO_TEST_ORDER:-default}  (PORTICO_TEST_ORDER, tests/Portico.Api.Tests/Infrastructure/ReversibleTestFramework.cs; when it is reverse the framework's own diagnostic line appears in the output below)"
  if [ -n "$FILTER" ]; then dotnet test tests/Portico.Api.Tests --filter "$FILTER" --logger "console;verbosity=normal" -- xUnit.DiagnosticMessages=true 2>&1; else dotnet test tests/Portico.Api.Tests -- xUnit.DiagnosticMessages=true 2>&1; fi
  status=$?
  echo "exit: $status"
} > "$LOG"
tail -8 "$LOG"
exit "$status"
