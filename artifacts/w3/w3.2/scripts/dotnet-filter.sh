#!/usr/bin/env bash
# A filtered run of the .NET suite, with its evidence log, optionally with a MUTATION applied (a committed patch) for a "mutant is caught" proof.
#
#   artifacts/w3/w3.2/scripts/dotnet-filter.sh <out dir, relative to the repo root> <label> <names> [mutation.patch]
#
#   <names>  test names or classes joined with "|" ("BusinessPagesTests|StaffGateTests"), each matched as FullyQualifiedName~name; "ALL" runs everything.
#   mutation.patch  applied with `git apply` before the run and reverted after it (also on an interrupt). The log then carries a "mutation: <patch>"
#            line right after the head SHA, so a red log says which edit made it red.
#
# The suite starts its own Postgres through Testcontainers (a throwaway container per run, removed by the library): this script starts, drops and alters
# nothing else. Writes <label>.log (head SHA first, the failing tests, the totals) and <label>.trx. PORTICO_TEST_CLASS_ORDER is passed through.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." || exit 2
OUT="${1:?out dir}"; LABEL="${2:?label}"; NAMES="${3:?names or ALL}"; MUTATION="${4:-}"
mkdir -p "$OUT"
HEAD=$(git rev-parse HEAD)
MUTATED=0
revert() { if [ "$MUTATED" = 1 ]; then git apply -R "$MUTATION" && MUTATED=0; fi; }
trap revert EXIT
if [ -n "$MUTATION" ]; then
  git apply "$MUTATION" || { echo "the mutation does not apply: $MUTATION" >&2; exit 3; }
  MUTATED=1
fi
FILTER=""
if [ "$NAMES" != "ALL" ]; then
  IFS='|' read -ra parts <<< "$NAMES"
  for p in "${parts[@]}"; do FILTER="${FILTER:+$FILTER|}FullyQualifiedName~$p"; done
fi
{
  echo "$HEAD"
  [ -n "$MUTATION" ] && echo "mutation: $MUTATION"
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ') (a mutation counts)"
  echo "filter: ${FILTER:-ALL}   class order: ${PORTICO_TEST_CLASS_ORDER:-default}"
  if [ -z "$FILTER" ]; then
    dotnet test tests/Portico.Api.Tests --logger "trx;LogFileName=$LABEL.trx" --results-directory "$OUT" 2>&1
  else
    dotnet test tests/Portico.Api.Tests --filter "$FILTER" --logger "trx;LogFileName=$LABEL.trx" --results-directory "$OUT" 2>&1
  fi
} > "$OUT/$LABEL.full"
revert
trap - EXIT
HEADLINES=3; [ -n "$MUTATION" ] && HEADLINES=4
{ head -"$HEADLINES" "$OUT/$LABEL.full"; grep -E "^(Passed|Failed)!|\[FAIL\]|error CS" "$OUT/$LABEL.full" | cut -c1-240 | sort -u; } > "$OUT/$LABEL.log"
rm "$OUT/$LABEL.full"
tail -n 12 "$OUT/$LABEL.log"
