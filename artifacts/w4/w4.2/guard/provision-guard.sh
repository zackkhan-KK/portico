#!/usr/bin/env bash
# Shows the e2e provisioning guard refusing, and accepting only a database marked as a throwaway.
# Needs a local Postgres (PGHOST/PGPORT/PGUSER/PGPASSWORD) holding: portico_e2e (made by setup.sh, so marked) and an
# unmarked database named "customers" (created here if absent). Output is the committed evidence; its first line is the head SHA.
cd "$(dirname "$0")/../../../.."
echo "$(git rev-parse HEAD)"
KEYS="${TMPDIR:-/tmp}/guard-keys"; OUTF="${TMPDIR:-/tmp}/guard-accounts.json"; mkdir -p "$KEYS"; rm -f "$OUTF"
psql -X -q -d postgres -tc "select 1 from pg_database where datname='customers'" | grep -q 1 || psql -X -q -d postgres -c "create database customers"
cs() { echo "Host=${1:-$PGHOST};Port=$PGPORT;Database=$2;Username=$PGUSER;Password=$PGPASSWORD"; }
prov() { dotnet run --no-build --project tests/E2eProvision -- --keys "$KEYS" --out "$OUTF" 2>&1 | grep -E "Refusing|is required|Unexpected|Provisioned" | head -1 | cut -c1-260; }

echo "--- 1. a database on another machine:"
PORTICO_E2E_DB="$(cs db.prod.example portico_e2e)" prov
echo "--- 2. this machine, a database with no marker (the ordinary one):"
PORTICO_E2E_DB="$(cs "$PGHOST" customers)" prov
echo "--- 3. the same, with the old 'I mean it' variable set: a variable alone is not enough (CI cannot pass it by setting one):"
PORTICO_E2E_CONFIRM=1 PORTICO_E2E_DB="$(cs "$PGHOST" customers)" prov
echo "--- 4. no PORTICO_E2E_DB at all (a connection string is not accepted on the command line):"
env -u PORTICO_E2E_DB dotnet run --no-build --project tests/E2eProvision -- --db "Host=127.0.0.1;Database=portico" --keys "$KEYS" --out "$OUTF" 2>&1 | grep -E "is required|Unexpected" | head -1 | cut -c1-200
echo "--- 5. the script, a remote PGHOST:"
PGHOST=db.prod.example PGPORT=5432 PGUSER=u PGPASSWORD=p PORTICO_APP_PASSWORD=x PORTICO_AUTH_PASSWORD=y tests/scripts/e2e-local.sh 2>&1 | head -1; echo "exit ${PIPESTATUS[0]}"
echo "--- 6. no accounts file was written by any of the above:"
ls "$OUTF" 2>&1 | head -1
echo "--- 7. a database its creator marked (portico_e2e, made by setup.sh): accepted"
PORTICO_E2E_DB="$(cs "$PGHOST" portico_e2e)" prov
echo "--- 8. the marker as the database stores it:"
psql -X -At -d postgres -c "select datname, shobj_description(oid,'pg_database') from pg_database where datname in ('portico_e2e','customers') order by 1"
