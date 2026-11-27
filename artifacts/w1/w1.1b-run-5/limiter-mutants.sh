#!/usr/bin/env bash
# Round 3 item 3: each rate-limiter protection, reverted ONE at a time in AuthRateLimiter.cs, must turn a unit test red.
#   limiter-mutants.sh <head-sha>
# The source file is restored from a copy after every mutant (and on exit).
set -u
cd "$(dirname "${BASH_SOURCE[0]}")/../../.."
SHA="${1:?usage: limiter-mutants.sh <head-sha>}"
SRC=src/Portico.Api/Infrastructure/Http/AuthRateLimiter.cs
GOOD="$(mktemp)"; cp "$SRC" "$GOOD"
trap 'cp "$GOOD" "$SRC"' EXIT

echo "HEAD $SHA"
killed=0; total=0
mutant() {   # mutant <label> <sed expression>
  local label="$1" expr="$2"
  total=$((total + 1))
  cp "$GOOD" "$SRC"
  sed -i '' -e "$expr" "$SRC"
  echo "== mutant $total: $label"
  diff "$GOOD" "$SRC" | sed 's/^/   | /' | cut -c1-200
  if cmp -s "$GOOD" "$SRC"; then echo "   MUTATION DID NOT APPLY"; return; fi
  out="$(dotnet test tests/Portico.Api.Tests --filter 'FullyQualifiedName~AuthRateLimiterUnitTests' 2>&1)"
  if grep -aq 'error CS' <<< "$out"; then echo "   DID NOT COMPILE"; return; fi
  if grep -aq 'Failed!' <<< "$out"; then
    killed=$((killed + 1))
    echo "   KILLED: $(grep -a '^  Failed ' <<< "$out" | sed 's/^  Failed Portico.Api.Tests.AuthRateLimiterUnitTests.//; s/ \[.*//' | paste -sd';' - | cut -c1-260)"
  else
    echo "   SURVIVED: every unit test stayed green"
  fi
}

mutant "the per-email limit counts every check (successes included)"  's/PerEmailPerMinute, count: false, out retryAfterSeconds/PerEmailPerMinute, count: true, out retryAfterSeconds/'
mutant "IPv6 is keyed by the FULL address, not the /64"                 's/Array.Clear(bytes, 8, 8);/Array.Clear(bytes, 0, 0);/'
mutant "one global overflow bucket instead of 64 shards"                's/key = \$"overflow:{kind}:{(uint)StringComparer.Ordinal.GetHashCode(subject) % OverflowShards}";/key = "overflow:" + kind;/'
mutant "the 600 / 100 production caps are removed"                      's/PerIpPerMinute > MaxPerIpPerMinute || PerEmailPerMinute > MaxPerEmailPerMinute/false/'

echo "RESULT: $killed of $total limiter mutants killed"
[[ $killed -eq $total ]]
