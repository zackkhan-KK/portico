#!/usr/bin/env bash
# Generates one evidence log for W1.1e.2 (gap 24 X-Forwarded-Proto, gap 18 upload rate, F3 prefixes, the listener items).
#
#   artifacts/w1/w1.1e.2/run-evidence.sh <log name> [<dotnet test --filter expression>] [forward|reverse]
#
# The log is artifacts/w1/w1.1e.2/<log name>.log. Its FIRST line is the full `git rev-parse HEAD`. The script REFUSES to run unless src/, tests/ and
# db/ are exactly what HEAD has (no tracked change, no untracked file there), so the stamp always names the tree that was tested.
#   - <filter> empty: the whole suite;  the focused set is FOCUSED below (the classes this slice adds or changes).
#   - reverse sets PORTICO_TEST_ORDER=reverse (the suite runs its classes in reverse order in the same process).
# `pipefail` is on, and a BUILD that fails stops the run with exit 7 and a log that says so: no test result is ever recorded for a tree that did not build.
# Skips: the IPv6-loopback tests may be opted out with PORTICO_ALLOW_NO_IPV6=1; every such skip is written to a ledger (PORTICO_SKIP_LEDGER, set here to
# <log name>-skip-ledger.txt) and copied to the END of the log. "# skips: none" means the tests that need ::1 ran.
# Run it OUTSIDE a restrictive sandbox: the suite needs the Docker socket (Testcontainers) and real Kestrel on loopback (artifacts/w1/w1.1e/README.md says why).
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
FOCUSED='FullyQualifiedName~ForwardedProto|FullyQualifiedName~UploadRateLimit|FullyQualifiedName~ConcurrencyCap|FullyQualifiedName~FrameworkForwardedHeaders'
name="${1:?usage: run-evidence.sh <log name> [filter|focused] [forward|reverse]}"
filter="${2:-}"
[ "$filter" = "focused" ] && filter="$FOCUSED"
order="${3:-forward}"

if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first, so the HEAD stamp names what was tested)." >&2
  exit 3
fi

out="artifacts/w1/w1.1e.2/${name}.log"
ledger="artifacts/w1/w1.1e.2/${name}-skip-ledger.txt"
rm -f "$ledger"
export PORTICO_SKIP_LEDGER="$ledger"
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
  echo "# commands: dotnet build tests/Portico.Api.Tests -v q ; $([ "$order" = reverse ] && echo 'PORTICO_TEST_ORDER=reverse ')dotnet test ${args[*]}"
  tail -3 "$build_log"
} > "$out"

if [ "$order" = "reverse" ]; then
  PORTICO_TEST_ORDER=reverse dotnet test "${args[@]}" >> "$out" 2>&1
else
  dotnet test "${args[@]}" >> "$out" 2>&1
fi
status=$?

if [ -s "$ledger" ]; then
  { echo "# SKIPS (ledgered, from PORTICO_ALLOW_NO_IPV6=1):"; cat "$ledger"; } >> "$out"
else
  echo "# skips: none" >> "$out"
fi
grep -E '^(Passed|Failed)!' "$out" || echo "no summary line in $out"
exit $status
