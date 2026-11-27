#!/usr/bin/env bash
# Proves rollback_012_check.sh is not a rubber stamp: it must FAIL against each deficient 012_down.sql in
# db/tests/rollback_012_deficient/, and for the REASON the file is deficient (the snapshot comparison), not by accident.
# CI runs it; setup.sh runs rollback_012_check.sh itself against the real down file.
#
#   db/tests/rollback_012_deficient_check.sh <database-name-prefix>
# Connection comes from the standard PG* env vars; superuser required.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: rollback_012_deficient_check.sh <database-name-prefix>}"
fail() { echo "DEFICIENT ROLLBACK 012 CHECK FAILED: $*" >&2; exit 1; }
n=0
for f in db/tests/rollback_012_deficient/*.sql; do
  n=$((n + 1))
  db="${PREFIX}_d$n"
  psql -X -q -c "create database $db" postgres || fail "could not create $db"
  out="$(ROLLBACK_FILE_012="$f" db/tests/rollback_012_check.sh "$db" 2>&1)"; status=$?
  [[ $status -ne 0 ]] || fail "rollback_012_check.sh PASSED against the deficient rollback $f"
  grep -q "not the database before 012" <<< "$out" || fail "it failed against $f, but not on the snapshot comparison: $(head -c 300 <<< "$out")"
  # The red must NAME ONLY the pin rows the deficient file leaves behind: exactly the two pins 012 added, nothing else.
  named="$(grep -o 'left its pin rows behind: .*' <<< "$out" | sed 's/^left its pin rows behind: //' | tr -d '\r')"
  expected="pin|portico_app|export_download_open(uuid,uuid,integer) pin|portico_app|export_request(uuid,text,text,integer)"
  [[ "$named" == "$expected" ]] || fail "it failed against $f, but the rows it names are not exactly the two pin rows. Named: [$named] Expected: [$expected]"
  echo "red as required: $(basename "$f")"
  psql -X -q -c "drop database if exists $db" postgres
done
[[ $n -ge 1 ]] || fail "no deficient rollback files found"
echo "rollback_012_deficient: the check goes red against all $n deficient rollbacks"
