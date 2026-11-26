#!/usr/bin/env bash
# Portico — create the database, apply migrations, seed Lake Forest, run the isolation tests.
# Usage:  ./setup.sh            (uses local postgres, database "portico")
#         DB=mydb ./setup.sh
# Connection comes from the standard PG* env vars (PGHOST, PGPORT, PGUSER, PGPASSWORD).
#
# The isolation tests run in their own database, "${DB}_test", built from the
# migrations plus db/seed/000_test_fixture.sql only. The fixture defines its own
# 'lakeforest' tenant, so loading it on top of the real seed collides on
# tenant.slug and silently drops 'othercity' (see docs/NOTES.md, item 4).
set -euo pipefail
DB="${DB:-portico}"
TEST_DB="${DB}_test"
EXPECTED_PASSES=10
PSQL="psql -v ON_ERROR_STOP=1 -q"

recreate() {
  psql -q -c "drop database if exists $1;" postgres
  psql -q -c "create database $1;" postgres
}

migrate() {
  for f in db/migrations/*.sql; do echo "    $f"; $PSQL -d "$1" -f "$f"; done
}

echo "==> creating database $DB"
recreate "$DB"

echo "==> migrations"
migrate "$DB"

echo "==> seed"
$PSQL -d "$DB" -f db/seed/001_lakeforest.sql
echo "    Lake Forest tenant and both form definitions loaded"

if [[ -n "${PORTICO_APP_PASSWORD:-}" ]]; then
  # Environment provisioning, not schema: 002_rls.sql creates portico_app as NOLOGIN.
  echo "alter role portico_app login password :'pw';" | psql -v ON_ERROR_STOP=1 -q -v pw="$PORTICO_APP_PASSWORD" -d "$DB"
  echo "    portico_app may now log in (password from PORTICO_APP_PASSWORD)"
fi

echo "==> isolation tests (database $TEST_DB)"
recreate "$TEST_DB"
migrate "$TEST_DB" > /dev/null
$PSQL -d "$TEST_DB" -f db/seed/000_test_fixture.sql

set +e
output="$(psql -v ON_ERROR_STOP=1 -d "$TEST_DB" -f db/tests/isolation_test.sql 2>&1)"
status=$?
set -e
echo "$output" | grep -E "pass|FAIL|ERROR" || true

passes="$(echo "$output" | grep -c "pass  " || true)"
if [[ $status -ne 0 || "$passes" -ne $EXPECTED_PASSES ]]; then
  echo
  echo "Isolation tests FAILED: $passes/$EXPECTED_PASSES passed (psql exit $status)." >&2
  exit 1
fi

echo
echo "All $EXPECTED_PASSES isolation tests passed."
echo "Done. Connect with: psql -d $DB"
