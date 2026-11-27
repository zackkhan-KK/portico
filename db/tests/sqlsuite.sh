#!/bin/sh
# usage: sqlsuite.sh <dbname> <migration-011-file> [suite file] ; builds a fresh database from db/migrations (011 replaced by the given file) and runs the 011 suite.
cd "$(dirname "$0")/../.." || exit 1
export PGHOST=127.0.0.1 PGPORT=55472 PGUSER=postgres PGPASSWORD=w21pw
DB="$1"; M011="$2"; SUITE="${3:-db/tests/submit_v2_011_test.sql}"
psql -q -c "create database $DB" postgres || exit 1
for f in db/migrations/*.sql; do
  case "$f" in
    *011_submit_v2.sql) psql -q -v ON_ERROR_STOP=1 -d "$DB" -f "$M011" > /dev/null 2>&1 || { echo "011 failed to apply"; exit 1; } ;;
    *) psql -q -v ON_ERROR_STOP=1 -d "$DB" -f "$f" > /dev/null 2>&1 || { echo "$f failed to apply"; exit 1; } ;;
  esac
done
[ -f db/seed/000_test_fixture.sql ] && [ "$SUITE" = "db/tests/isolation_test.sql" ] && psql -q -d "$DB" -f db/seed/000_test_fixture.sql > /dev/null
psql -v ON_ERROR_STOP=1 -d "$DB" -f "$SUITE" 2>&1 | tee /tmp/sqlsuite-$DB.log | grep -E "FAIL|ERROR" | head -3
echo "passes: $(grep -c 'NOTICE:  pass  ' /tmp/sqlsuite-$DB.log)"
