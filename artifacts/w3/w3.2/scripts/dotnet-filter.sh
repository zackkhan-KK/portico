#!/usr/bin/env bash
# Usage: w32_run.sh <outdir under artifacts/w3/w3.2> <label> <filter-or-ALL> [class order]
# Writes <label>.log (head SHA first, FAIL lines, totals) and <label>.trx.
cd /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-ac0b79221a4a7c443
dir="$1"; label="$2"; filter="$3"; order="${4:-default}"
OUT="artifacts/w3/w3.2/$dir"
mkdir -p "$OUT"
export PORTICO_TEST_CLASS_ORDER="$order"
{
  echo "$(git rev-parse HEAD)"
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
  echo "filter: $filter   class order: $order"
  if [ "$filter" = "ALL" ]; then
    dotnet test tests/Portico.Api.Tests --logger "trx;LogFileName=$label.trx" --results-directory "$OUT" 2>&1
  else
    dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~$filter" --logger "trx;LogFileName=$label.trx" --results-directory "$OUT" 2>&1
  fi
} > "$OUT/$label.full"
{ head -3 "$OUT/$label.full"; grep -E "^(Passed|Failed)!|\[FAIL\]|error CS" "$OUT/$label.full" | cut -c1-240 | sort -u; } > "$OUT/$label.log"
rm "$OUT/$label.full"
tail -n 12 "$OUT/$label.log"
