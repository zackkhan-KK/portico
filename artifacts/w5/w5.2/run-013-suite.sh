#!/usr/bin/env bash
# Builds a fresh database from the migrations of THIS tree and runs the export worker suite (db/tests/export_worker_013_test.sql) on it. Used by run-evidence.sh
# (stages suite013), against the red tree (no 013: the suite must fail on its first assertion) and the green tree (97 passes).
#
#   artifacts/w5/w5.2/run-013-suite.sh <new-database-name>
# Connection from the standard PG* env vars; superuser. The database must NOT exist (nothing is dropped here).
set -uo pipefail
cd "${TREE:-$(dirname "${BASH_SOURCE[0]}")/../../..}"
DBN="${1:?usage: run-013-suite.sh <new database name> [suite file]}"
SUITE="${2:-db/tests/export_worker_013_test.sql}"   # W5.3: the retention suite is db/tests/export_retention_013_test.sql
psql -X -q -v ON_ERROR_STOP=1 -c "create database $DBN" postgres || exit 3
for f in db/migrations/*.sql; do
  PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$DBN" -f "$f" > /dev/null || { echo "MIGRATION FAILED: $f"; exit 4; }
done
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)"
status=$?
grep -E 'FAIL|ERROR' <<< "$out" | head -5
echo "passes: $(grep -c 'NOTICE:  pass  ' <<< "$out")"
echo "psql exit: $status"
exit $status
