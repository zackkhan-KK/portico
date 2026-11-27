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
# Sign-in and claim run on their own login-only role (migration 010), with its own password, different from portico_app's.
AUTH_PW="portico_auth_serve_pw"
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_auth login password '$AUTH_PW'"

openssl req -x509 -newkey rsa:2048 -nodes -keyout "$WORK/key.pem" -out "$WORK/cert.pem" -days 2 \
  -subj "/CN=lakeforest.localhost" -addext "subjectAltName=DNS:lakeforest.localhost,DNS:othercity.localhost,DNS:localhost" 
openssl pkcs12 -export -out "$WORK/cert.pfx" -inkey "$WORK/key.pem" -in "$WORK/cert.pem" -passout pass:serve 

export ConnectionStrings__App="Host=${PGHOST:-127.0.0.1};Port=${PGPORT:-5432};Database=$APPDB;Username=portico_app;Password=$APP_PW"
export ConnectionStrings__Auth="Host=${PGHOST:-127.0.0.1};Port=${PGPORT:-5432};Database=$APPDB;Username=portico_auth;Password=$AUTH_PW"
# The claim link in an invitation is built from this, never from the request: with the port, so the link opens this app.
DEFAULT_BASE="https://{tenant}.localhost:$PORT"
export Public__BaseUrlTemplate="${Public__BaseUrlTemplate:-$DEFAULT_BASE}"
export Attachments__RootPath="$WORK/attachments"
export DataProtection__KeysPath="$WORK/keys"
export ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Development}"
export ASPNETCORE_URLS="https://localhost:$PORT"
export ASPNETCORE_Kestrel__Certificates__Default__Path="$WORK/cert.pfx"
export ASPNETCORE_Kestrel__Certificates__Default__Password="serve"
# The claim mailer writes one JSON file per message here (W1.1c FileOutboxClaimMailer); the tests read the same directory as PORTICO_OUTBOX_PATH.
mkdir -p "$WORK/outbox"
export Mail__OutboxPath="$WORK/outbox"
# The staff API allows 60 requests a minute per staff member (Limits:StaffRequestsPerMinute). The end-to-end specs sign the same
# three staff accounts in for every test and read far more than that in a minute, so the app SERVED FOR TESTS lifts the ceiling.
# The ceiling itself is proven by the .NET suite (StaffRateLimitTests); production and development keep the default.
export Limits__StaffRequestsPerMinute="${Limits__StaffRequestsPerMinute:-5000}"
# Likewise the sign-in limiter (RateLimit:Auth, W1.1c): 60 requests a minute per client address, and the authz matrix and every spec sign in
# from one address. Lifted here (Development allows it; it is refused in production); the limiter itself is proven by the .NET suite.
export RateLimit__Auth__PerIpPerMinute="${RateLimit__Auth__PerIpPerMinute:-100000}"
export RateLimit__Auth__PerEmailPerMinute="${RateLimit__Auth__PerEmailPerMinute:-1000}"
# And the claim-invitation cooldown (one per business per 10 minutes, W1.1c): the authz matrix invites the same unclaimed business as a reviewer and
# then as an admin, and flow 2 invites it again. The cooldown is proven by the .NET suite (InvitationThrottleTests).
export Invitations__PerBusinessCooldownSeconds="${Invitations__PerBusinessCooldownSeconds:-0}"
echo "database $APPDB, work dir $WORK, outbox $WORK/outbox"
cd "$SRC"
exec dotnet run --project src/Portico.Api --no-launch-profile -c Release
