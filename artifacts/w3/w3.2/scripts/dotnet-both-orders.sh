#!/usr/bin/env bash
# The whole .NET suite in the default class order and in the reverse order, at the current head.
#   artifacts/w3/w3.2/scripts/dotnet-both-orders.sh <checkout> <out-dir, relative to the checkout>
# The suite starts its own Postgres through Testcontainers (a throwaway container per run, removed by the library); this script
# starts, drops and alters nothing. Every log's first line is the head SHA.
set -uo pipefail
cd "${1:?checkout}" || exit 2
OUT="$PWD/${2:?out dir}"
mkdir -p "$OUT"
HEAD=$(git rev-parse HEAD)
for order in default reverse; do
  {
    echo "$HEAD"
    echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
    echo "PORTICO_TEST_CLASS_ORDER=$order"
    PORTICO_TEST_CLASS_ORDER=$order PORTICO_TEST_CLASS_ORDER_LOG="$OUT/order-$order.txt" \
      dotnet test tests/Portico.Api.Tests --logger "trx;LogFileName=dotnet-$order.trx" --logger "console;verbosity=normal" --results-directory "$OUT" 2>&1 \
      | grep -E "^(Passed|Failed)!|Total tests|^ +Passed:|^ +Failed:|^ +Skipped:|Failed Portico|\[FAIL\]"
  } > "$OUT/dotnet-$order.log" 2>&1
  echo "$order: $(grep -E 'Total tests|Passed:|Failed:|Skipped:|^(Passed|Failed)!' "$OUT/dotnet-$order.log" | tr -s ' ' | tr '\n' ' ')"
done
