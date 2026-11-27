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
# GUARD, before anything else (bin/throwaway-guard.sh): this script runs `create database` and `alter role ... password` on whatever PG* points at. It refuses a connection that is not
# to this machine (a convenience: a port-forward makes 127.0.0.1 remote) and, THE CONTROL, a cluster that was not marked as a throwaway by whoever created it and that
# bin/mark-throwaway-cluster.sh found fresh. No variable overrides either. PGHOST must be set.
. "$(dirname "${BASH_SOURCE[0]}")/throwaway-guard.sh"
throwaway_refuse_unless_loopback
throwaway_refuse_unless_marked
throwaway_warn_if_unexpected_databases       # this script only creates and alters, so it warns (the scripts that drop refuse)
SRC="${1:?checkout dir}"; PORT="${2:?port}"; WORK="${3:-$(mktemp -d "${TMPDIR:-/tmp}/portico-serve.XXXXXX")}"
APPDB="${APPDB:-portico_serve_$$}"
throwaway_refuse_unless_db_name "$APPDB"          # it goes into SQL unquoted
APP_PW="portico_app_serve_pw"
mkdir -p "$WORK/attachments" "$WORK/keys"
# W2.2's app refuses to start unless the attachment root is mode 0700 (owner only). Harmless for an app that has no attachments yet.
chmod 700 "$WORK/attachments"

psql -X -q -v ON_ERROR_STOP=1 -c "create database $APPDB" postgres
# This database exists to be served and tested against, and says so: tests/E2eProvision refuses any database without this
# comment (it is not enough to set a variable when the provisioner runs).
psql -X -q -v ON_ERROR_STOP=1 -c "comment on database $APPDB is 'portico:e2e-throwaway'" postgres
for f in "$SRC"/db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$APPDB" -f "$f"; done
psql -X -q -v ON_ERROR_STOP=1 -d "$APPDB" -f "$SRC/db/seed/001_lakeforest.sql"
# A second tenant (othercity, with its own active forms) so tenant isolation is tested against a database that holds more than one.
# The file lives next to THIS script's repository, not in the app checkout being served (which may be an older export).
OTHER="$(cd "$(dirname "$0")/.." && pwd)/tests/fixtures/serve-othercity.sql"
if [[ -f "$OTHER" ]]; then psql -X -q -v ON_ERROR_STOP=1 -d "$APPDB" -f "$OTHER"; fi
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_app login password '$APP_PW'"

# The sign-in login (010, portico_auth) and the scan worker's login (011, portico_scanner) exist only once those migrations have run, so each is provisioned ONLY IF
# its role exists: on a checkout that predates them this block does nothing. Each has its OWN password (PORTICO_AUTH_PASSWORD, PORTICO_SCANNER_PASSWORD; the three
# logins must not share one, and this script refuses if they do), and the app is given the matching connection string (ConnectionStrings:Auth, ConnectionStrings:Scanner).
# The app refuses to start without the first once 010 is applied; without the second, outside Development and Testing, it also refuses, and in Development the scan
# worker simply does not run.
AUTH_PW="${PORTICO_AUTH_PASSWORD:-portico_auth_serve_pw}"
SCANNER_PW="${PORTICO_SCANNER_PASSWORD:-portico_scanner_serve_pw}"
if [[ "$APP_PW" == "$AUTH_PW" || "$APP_PW" == "$SCANNER_PW" || "$AUTH_PW" == "$SCANNER_PW" ]]; then
  echo "the app, auth and scanner logins must have three different passwords (PORTICO_AUTH_PASSWORD, PORTICO_SCANNER_PASSWORD)" >&2; exit 2
fi
role_exists() { [[ "$(psql -X -At -d postgres -c "select count(*) from pg_roles where rolname = '$1'")" == 1 ]]; }
CONN_BASE="Host=${PGHOST:-127.0.0.1};Port=${PGPORT:-5432};Database=$APPDB"
if role_exists portico_auth; then
  psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_auth login password '$AUTH_PW'"
  export ConnectionStrings__Auth="$CONN_BASE;Username=portico_auth;Password=$AUTH_PW"
fi
if role_exists portico_scanner; then
  psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_scanner login password '$SCANNER_PW'"
  export ConnectionStrings__Scanner="$CONN_BASE;Username=portico_scanner;Password=$SCANNER_PW"
  # The worker's loop interval is Scanner:Worker:IntervalSeconds (default 15 s): a runner that wants a faster one exports Scanner__Worker__IntervalSeconds. Clamd is Scanner__Clamd__Endpoint.
fi

openssl req -x509 -newkey rsa:2048 -nodes -keyout "$WORK/key.pem" -out "$WORK/cert.pem" -days 2 \
  -subj "/CN=lakeforest.localhost" -addext "subjectAltName=DNS:lakeforest.localhost,DNS:othercity.localhost,DNS:localhost" 
openssl pkcs12 -export -out "$WORK/cert.pfx" -inkey "$WORK/key.pem" -in "$WORK/cert.pem" -passout pass:serve 

export ConnectionStrings__App="Host=${PGHOST:-127.0.0.1};Port=${PGPORT:-5432};Database=$APPDB;Username=portico_app;Password=$APP_PW"
export Attachments__RootPath="$WORK/attachments"
export DataProtection__KeysPath="$WORK/keys"
export ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Development}"
export ASPNETCORE_URLS="https://localhost:$PORT"
export ASPNETCORE_Kestrel__Certificates__Default__Path="$WORK/cert.pfx"
export ASPNETCORE_Kestrel__Certificates__Default__Password="serve"
# The claim mailer writes one JSON file per message here (W1.1c FileOutboxClaimMailer); the tests read the same directory as PORTICO_OUTBOX_PATH.
mkdir -p "$WORK/outbox"
export Mail__OutboxPath="$WORK/outbox"
# One source for the request-body deadline: the specs read PORTICO_BODY_DEADLINE_SECONDS (tests/e2e/request-limits.spec.ts), the app reads
# Intake:BodyDeadlineSeconds. Setting the first sets the second to the SAME number, so the two cannot drift; bin/count-probe.sh checks it.
if [[ -n "${PORTICO_BODY_DEADLINE_SECONDS:-}" ]]; then export Intake__BodyDeadlineSeconds="$PORTICO_BODY_DEADLINE_SECONDS"; fi
# The staff API allows 60 requests a minute per staff member (Limits:StaffRequestsPerMinute). The end-to-end specs sign the same
# three staff accounts in for every test and read far more than that in a minute, so the app SERVED FOR TESTS lifts the ceiling.
# The ceiling itself is proven by the .NET suite (StaffRateLimitTests); production and development keep the default.
export Limits__StaffRequestsPerMinute="${Limits__StaffRequestsPerMinute:-5000}"
echo "database $APPDB, work dir $WORK, outbox $WORK/outbox, attachments $WORK/attachments, body deadline ${Intake__BodyDeadlineSeconds:-default}"
cd "$SRC"
exec dotnet run --project src/Portico.Api --no-launch-profile -c Release
