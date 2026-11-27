#!/bin/sh
# usage: sqlsuite.sh <dbname> <migration-011-file> [suite file]
# Builds a fresh database from db/migrations (011 replaced by the given file) and runs the 011 suite against it; prints the first FAIL or ERROR and the pass count.
# The connection is the standard PG* environment (PGHOST, PGPORT, PGUSER, PGPASSWORD): nothing is hard-coded here, and the role must be a superuser.
# Run from anywhere; it changes into the repository root first.
cd "$(dirname "$0")/../../../.." || exit 1
: "${PGHOST:?set PGHOST, PGPORT, PGUSER and PGPASSWORD (a superuser on a throwaway server)}"
: "${PGUSER:?set PGUSER}"
DB="$1"; M011="$2"; SUITE="${3:-db/tests/submit_v2_011_test.sql}"
[ -n "$DB" ] && [ -f "$M011" ] || { echo "usage: sqlsuite.sh <dbname> <migration-011-file> [suite file]" >&2; exit 64; }
psql -q -c "create database $DB" postgres || exit 1
for f in db/migrations/*.sql; do
  case "$f" in
    *011_submit_v2.sql) psql -q -v ON_ERROR_STOP=1 -d "$DB" -f "$M011" > /dev/null 2>&1 || { echo "011 failed to apply"; exit 1; } ;;
    *) psql -q -v ON_ERROR_STOP=1 -d "$DB" -f "$f" > /dev/null 2>&1 || { echo "$f failed to apply"; exit 1; } ;;
  esac
done
LOG="${TMPDIR:-/tmp}/sqlsuite-$DB.log"
psql -v ON_ERROR_STOP=1 -d "$DB" -f "$SUITE" 2>&1 | tee "$LOG" | grep -E "FAIL|ERROR" | head -3
echo "passes: $(grep -c 'NOTICE:  pass  ' "$LOG")"
