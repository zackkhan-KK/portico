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
  echo "class order: ${PORTICO_TEST_CLASS_ORDER:-default}  (PORTICO_TEST_CLASS_ORDER; order actually used is at the end)"
  if [ -n "$FILTER" ]; then dotnet test tests/Portico.Api.Tests --filter "$FILTER" --logger "console;verbosity=normal" 2>&1; else dotnet test tests/Portico.Api.Tests 2>&1; fi
  status=$?
  echo "exit: $status"
  if [ -n "${PORTICO_TEST_CLASS_ORDER_LOG:-}" ] && [ -f "$PORTICO_TEST_CLASS_ORDER_LOG" ]; then echo "--- class order actually used:"; cat "$PORTICO_TEST_CLASS_ORDER_LOG"; fi
} > "$LOG"
tail -8 "$LOG"
exit "$status"
