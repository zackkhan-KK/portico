#!/usr/bin/env bash
# dotnet tests for the W9 shell slice. Testcontainers starts (and removes) its own Postgres; no other container is touched.
#
#   artifacts/w9/shell-1/scripts/dotnet-run.sh <log file> [dotnet test --filter expression]
#
# The log's first line is the head SHA. No filter = the whole suite.
set -uo pipefail
LOG="${1:?log file}"; FILTER="${2:-}"
cd "$(git rev-parse --show-toplevel)" || exit 2
mkdir -p "$(dirname "$LOG")"
{
  git rev-parse HEAD
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
  echo "filter: ${FILTER:-<none: whole suite>}"
  if [ -n "$FILTER" ]; then dotnet test tests/Portico.Api.Tests --filter "$FILTER" 2>&1; else dotnet test tests/Portico.Api.Tests 2>&1; fi
  echo "exit: $?"
} > "$LOG"
tail -8 "$LOG"
