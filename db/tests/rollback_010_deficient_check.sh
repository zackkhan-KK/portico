#!/usr/bin/env bash
# Proves rollback_010_check.sh is not a rubber stamp: it must FAIL against each deficient 010_down.sql in
# db/tests/rollback_010_deficient/ (a missing staff_user restore, a missing resolve_session restore, a no-op, a rollback that
# skips the business grants, one that skips section 5's claim_business body), and it must fail for the REASON the file
# is deficient, not for an accident. Each run builds its own database, so this takes about a minute per file; CI runs it,
# setup.sh does not (setup.sh runs rollback_010_check.sh itself against the real down file).
#
#   db/tests/rollback_010_deficient_check.sh <database-name-prefix>
# Connection comes from the standard PG* env vars; superuser required.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: rollback_010_deficient_check.sh <database-name-prefix>}"
fail() { echo "DEFICIENT ROLLBACK CHECK FAILED: $*" >&2; exit 1; }
n=0
for f in db/tests/rollback_010_deficient/*.sql; do
  n=$((n + 1))
  db="${PREFIX}_d$n"
  psql -X -q -c "create database $db" postgres || fail "could not create $db"
  out="$(ROLLBACK_FILE_010="$f" db/tests/rollback_010_check.sh "$db" 2>&1)"; status=$?
  [[ $status -ne 0 ]] || fail "rollback_010_check.sh PASSED against the deficient rollback $f"
  grep -q "not the database before 010" <<< "$out" || fail "it failed against $f, but not on the snapshot comparison: $(head -c 300 <<< "$out")"
  echo "red as required: $(basename "$f")"
  psql -X -q -c "drop database if exists $db" postgres
done
[[ $n -ge 5 ]] || fail "expected at least five deficient rollback files, found $n"
echo "rollback_010_deficient: the check goes red against all $n deficient rollbacks"
