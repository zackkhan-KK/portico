#!/usr/bin/env bash
# Portico — create the database, apply migrations, seed Lake Forest, run the isolation tests.
# Usage:  ./setup.sh            (uses local postgres, database "portico")
#         DB=mydb ./setup.sh
set -euo pipefail
DB="${DB:-portico}"
PSQL="psql -v ON_ERROR_STOP=1 -q"

echo "==> creating database $DB"
psql -q -c "drop database if exists $DB;" postgres
psql -q -c "create database $DB;" postgres

echo "==> migrations"
for f in db/migrations/*.sql; do echo "    $f"; $PSQL -d "$DB" -f "$f"; done

echo "==> seed"
$PSQL -d "$DB" -f db/seed/001_lakeforest.sql
echo "    Lake Forest tenant and both form definitions loaded"

echo "==> isolation tests"
psql -q -d "$DB" -f db/seed/000_test_fixture.sql
psql -d "$DB" -f db/tests/isolation_test.sql 2>&1 | grep -E "pass|FAIL" || true

echo
echo "Done. Connect with: psql -d $DB"
