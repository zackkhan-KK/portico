#!/usr/bin/env bash
# Serves a Portico checkout the way a CI job would: Kestrel over HTTPS (self-signed) against a Postgres 16 that
# this script prepares from that checkout's migrations and the Lake Forest seed. Used for the strict
# Playwright proofs of the e2e flows (tests run with PORTICO_IGNORE_HTTPS_ERRORS=1).
#
# Usage:  bin/serve-app.sh <checkout-dir> <port> [work-dir]       (PG* env = a superuser connection)
# APPDB names the database it creates (default portico_serve_<pid>). The first output line is "database <name>, work dir <dir>"; the app then
# runs in the foreground (start it with &). Used by the CI app job and, locally, for strict proofs against a served app.
# Needs: psql, openssl, dotnet. The app role portico_app gets a password only here (environment provisioning).
set -euo pipefail
SRC="${1:?checkout dir}"; PORT="${2:?port}"; WORK="${3:-$(mktemp -d "${TMPDIR:-/tmp}/portico-serve.XXXXXX")}"
APPDB="${APPDB:-portico_serve_$$}"
APP_PW="portico_app_serve_pw"
mkdir -p "$WORK/attachments" "$WORK/keys"

psql -X -q -v ON_ERROR_STOP=1 -c "create database $APPDB" postgres
for f in "$SRC"/db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$APPDB" -f "$f"; done
psql -X -q -v ON_ERROR_STOP=1 -d "$APPDB" -f "$SRC/db/seed/001_lakeforest.sql"
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_app login password '$APP_PW'"

openssl req -x509 -newkey rsa:2048 -nodes -keyout "$WORK/key.pem" -out "$WORK/cert.pem" -days 2 \
  -subj "/CN=lakeforest.localhost" -addext "subjectAltName=DNS:lakeforest.localhost,DNS:othercity.localhost,DNS:localhost" 2>/dev/null
openssl pkcs12 -export -out "$WORK/cert.pfx" -inkey "$WORK/key.pem" -in "$WORK/cert.pem" -passout pass:serve 2>/dev/null

export ConnectionStrings__App="Host=${PGHOST:-127.0.0.1};Port=${PGPORT:-5432};Database=$APPDB;Username=portico_app;Password=$APP_PW"
export Attachments__RootPath="$WORK/attachments"
export DataProtection__KeysPath="$WORK/keys"
export ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Development}"
export ASPNETCORE_URLS="https://localhost:$PORT"
export ASPNETCORE_Kestrel__Certificates__Default__Path="$WORK/cert.pfx"
export ASPNETCORE_Kestrel__Certificates__Default__Password="serve"
echo "database $APPDB, work dir $WORK"
cd "$SRC"
exec dotnet run --project src/Portico.Api --no-launch-profile -c Release
