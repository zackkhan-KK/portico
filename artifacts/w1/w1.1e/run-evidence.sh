#!/usr/bin/env bash
# Generates one evidence log for W1.1e (gap 18, the per-client concurrency cap).
#
#   artifacts/w1/w1.1e/run-evidence.sh <log name> [<dotnet test --filter expression>] [forward|reverse]
#
# The log is artifacts/w1/w1.1e/<log name>.log. Its FIRST line is the full `git rev-parse HEAD`. The script REFUSES to run unless src/, tests/ and
# db/ are exactly what HEAD has (no tracked change, no untracked file there), so the stamp always names the tree that was tested.
#   - <filter> empty: the whole suite;  e.g. "FullyQualifiedName~ConcurrencyCap" for the focused run.
#   - reverse sets PORTICO_TEST_ORDER=reverse (the suite runs its classes in reverse order in the same process).
# Run it OUTSIDE a restrictive sandbox: the suite needs the Docker socket (Testcontainers) and real Kestrel on loopback.
# See artifacts/w1/w1.1e/README.md for why.
set -u
cd "$(git rev-parse --show-toplevel)"
name="${1:?usage: run-evidence.sh <log name> [filter] [forward|reverse]}"
filter="${2:-}"
order="${3:-forward}"

if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first, so the HEAD stamp names what was tested)." >&2
  exit 3
fi

out="artifacts/w1/w1.1e/${name}.log"
args=(tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s)
[ -n "$filter" ] && args+=(--filter "$filter")

{
  git rev-parse HEAD
  echo "# order: ${order}; filter: ${filter:-<none: whole suite>}"
  echo "# commands: dotnet build tests/Portico.Api.Tests -v q ; ${order/forward/}${order/reverse/PORTICO_TEST_ORDER=reverse }dotnet test ${args[*]}"
  dotnet build tests/Portico.Api.Tests -v q 2>&1 | tail -3
  if [ "$order" = "reverse" ]; then
    PORTICO_TEST_ORDER=reverse dotnet test "${args[@]}" 2>&1
  else
    dotnet test "${args[@]}" 2>&1
  fi
} > "$out"
status=$?
grep -E '^(Passed|Failed)!' "$out" || echo "no summary line in $out"
exit $status
