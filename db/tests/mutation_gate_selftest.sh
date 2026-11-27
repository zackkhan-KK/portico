#!/usr/bin/env bash
# Self-test of the one comparison the mutation gate's kill confirmation rests on: norm_line (db/tests/mutation_gate.sh).
# A kill is CONFIRMED only when every rerun fails with the same assertion line as the first run, after norm_line. Two cases decide it:
#   - lines that differ ONLY in a uuid are the same assertion: the kill is confirmed;
#   - lines that differ in a digit (a count, a number) are different observations: the kill is NOT confirmed (the mutant goes INFRA).
# No database needed. Exit 0 when all cases hold, 1 otherwise.
set -u
GATE="${MUTATION_GATE:-$(cd "$(dirname "$0")" && pwd)/mutation_gate.sh}"
def="$(sed -n '/^norm_line()/p' "$GATE")"
[[ -n "$def" ]] || { echo "norm_line not found in $GATE"; exit 1; }
eval "$def"
fail=0
same()      { [[ "$(norm_line "$2")" == "$(norm_line "$3")" ]] && echo "ok   $1: confirmed (same assertion)" || { echo "FAIL $1: expected the same assertion"; fail=1; }; }
different() { [[ "$(norm_line "$2")" != "$(norm_line "$3")" ]] && echo "ok   $1: NOT confirmed (different observation)" || { echo "FAIL $1: expected a different assertion"; fail=1; }; }

same      "uuid-only difference" \
  "psql:t.sql:12: ERROR:  FAIL tenant 3f2c9a1e-0b7d-4c1a-9e55-123456789abc can read another tenant's segment" \
  "psql:t.sql:12: ERROR:  FAIL tenant 95b6cb63-2cc8-4409-8227-bc5375c29f2c can read another tenant's segment"
same      "upper-case uuid against lower-case" \
  "ERROR:  FAIL row 3F2C9A1E-0B7D-4C1A-9E55-123456789ABC visible" "ERROR:  FAIL row 3f2c9a1e-0b7d-4c1a-9e55-123456789abc visible"
different "a count differs (expected 0, got 1 against got 2)" \
  "psql:t.sql:36: ERROR:  FAIL staff sees all businesses : expected 3, got 4" \
  "psql:t.sql:36: ERROR:  FAIL staff sees all businesses : expected 3, got 5"
different "a number inside the text differs" \
  "ERROR:  FAIL varying assertion, observed value 123" "ERROR:  FAIL varying assertion, observed value 456"
different "a different assertion altogether" \
  "ERROR:  FAIL [D1] business sees only its own account row : expected 1, got 2" "ERROR:  FAIL [D2] business cannot READ the audit log : expected 0, got 1"
same      "identical lines" "ERROR:  FAIL x : expected 1, got 2" "ERROR:  FAIL x : expected 1, got 2"
exit $fail
