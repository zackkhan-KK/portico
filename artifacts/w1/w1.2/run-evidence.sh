#!/usr/bin/env bash
# Generates one evidence log for W1.2 (a prefetch is refused on reads).
#
#   artifacts/w1/w1.2/run-evidence.sh <log name> [<dotnet test --filter expression>] [forward|reverse]
#
# The log is artifacts/w1/w1.2/<log name>.log. Its FIRST line is the full `git rev-parse HEAD`. The script REFUSES to run unless src/, tests/ and
# db/ are exactly what HEAD has (no tracked change, no untracked file there), so the stamp always names the tree that was tested.
#   - <filter> empty: the whole suite;  e.g. "FullyQualifiedName~ConcurrencyCap" for the focused run.
#   - reverse sets PORTICO_TEST_CLASS_ORDER=reverse (main's ClassOrder: classes in reverse order in the same process).
# `pipefail` is on, and a BUILD that fails stops the run with exit 7 and a log that says so: no test result is ever recorded for a tree that did not build.
# Run it OUTSIDE a restrictive sandbox: the suite needs the Docker socket (Testcontainers) and real Kestrel on loopback. See artifacts/w1/w1.2/README.md.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
name="${1:?usage: run-evidence.sh <log name> [filter] [forward|reverse]}"
filter="${2:-}"
order="${3:-forward}"

if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first, so the HEAD stamp names what was tested)." >&2
  exit 3
fi

out="artifacts/w1/w1.2/${name}.log"
build_log="$(mktemp)"

if ! dotnet build tests/Portico.Api.Tests -v q > "$build_log" 2>&1; then
  { git rev-parse HEAD; echo "# BUILD FAILED: nothing was tested"; cat "$build_log"; } > "$out"
  echo "BUILD FAILED: see $out" >&2
  exit 7
fi

args=(tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s)
[ -n "$filter" ] && args+=(--filter "$filter")

{
  git rev-parse HEAD
  echo "# order: ${order}; filter: ${filter:-<none: whole suite>}"
  echo "# commands: dotnet build tests/Portico.Api.Tests -v q ; $([ "$order" = reverse ] && echo 'PORTICO_TEST_CLASS_ORDER=reverse ')PORTICO_TEST_CLASS_ORDER_LOG=<file> dotnet test ${args[*]}"
  tail -3 "$build_log"
} > "$out"

# The class order actually used is recorded in BOTH directions (main's ClassOrder writes it in any mode when PORTICO_TEST_CLASS_ORDER_LOG is set),
# so the forward and the reverse log can be compared line for line.
orderlog="$(mktemp)"
if [ "$order" = "reverse" ]; then
  PORTICO_TEST_CLASS_ORDER=reverse PORTICO_TEST_CLASS_ORDER_LOG="$orderlog" dotnet test "${args[@]}" >> "$out" 2>&1
else
  PORTICO_TEST_CLASS_ORDER_LOG="$orderlog" dotnet test "${args[@]}" >> "$out" 2>&1
fi
status=$?
{ echo "# class order used (${order}): $(wc -l < "$orderlog" | tr -d ' ') classes; first: $(head -n 1 "$orderlog"); last: $(tail -n 1 "$orderlog")"; } >> "$out"

grep -E '^(Passed|Failed)!' "$out" || echo "no summary line in $out"
exit $status
