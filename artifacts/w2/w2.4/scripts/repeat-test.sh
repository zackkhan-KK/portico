#!/bin/bash
# Runs ONE test (a dotnet test filter) N times, each under a time limit, and prints a tally. First line: the HEAD it ran at; second: the tree state.
# usage: repeat-test.sh <filter> <runs> [seconds per run, default 900]
cd "$(dirname "$0")/../../../.." || exit 1
FILTER="$1"; N="${2:-20}"; LIMIT="${3:-900}"
echo "$(git rev-parse HEAD)"
echo "git status --porcelain (untracked files included): $(git status --porcelain --untracked-files=normal -- . | tr '\n' ' ')"
echo "command: dotnet test tests/Portico.Api.Tests --no-build --filter \"$FILTER\"   x $N, each under ${LIMIT}s (with_timeout.py)"
echo "load average at the start: $(uptime | sed 's/.*load averages*: //')"
dotnet build tests/Portico.Api.Tests -v q 2>&1 | tail -3
pass=0; fail=0
for i in $(seq 1 "$N"); do
  out="$(python3 artifacts/w2/w2.4/scripts/with_timeout.py "$LIMIT" dotnet test tests/Portico.Api.Tests --no-build --filter "$FILTER" 2>&1 | cut -c1-400)"
  line="$(grep -E '^(Passed|Failed)!' <<<"$out" | head -1)"
  if grep -q '^Passed!' <<<"$line" && ! grep -q 'PORTICO-STEP-TIMEOUT' <<<"$out"; then pass=$((pass+1)); echo "run $i: $line"
  else fail=$((fail+1)); echo "run $i: FAILED: ${line:-no result line}"; echo "$out" | grep -vE '^\s*$' | head -60 | sed 's/^/    /'; fi
done
echo "RESULT: $pass passed, $fail failed, of $N"
[ "$fail" -eq 0 ]
