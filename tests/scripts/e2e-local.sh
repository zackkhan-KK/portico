#!/usr/bin/env bash
# Runs the Playwright e2e project against a locally started app. Nothing here is shared:
# it needs a Postgres you own, with migrations and the Lake Forest seed already applied (./setup.sh).
#
#   PGHOST=127.0.0.1 PGPORT=55473 PGUSER=postgres PGPASSWORD=... PORTICO_APP_PASSWORD=... \
#     tests/scripts/e2e-local.sh --project=e2e staff-queue
#
# Arguments are passed to `playwright test`, unless E2E_COMMAND is set: then that command runs instead, from tests/,
# against the same served app (used for cross-browser checks that are not specs). Environment:
#   DB                    database name (default portico), the one setup.sh created
#   PORTICO_APP_PASSWORD  password setup.sh gave the portico_app role (the app connects as portico_app)
#   E2E_PORT              HTTPS port for the app (default 7443)
#   E2E_WORK              scratch directory (default: a new mktemp -d); keeps the cert, DP keys, accounts, app log
#
# What it does: makes a throwaway self-signed certificate (the __Host- cookies and the Secure antiforgery
# cookie need HTTPS), provisions staff/business accounts with the app's own hasher (tests/E2eProvision),
# starts the app as portico_app on https://lakeforest.localhost:$E2E_PORT, runs Playwright with the
# surface check in STRICT mode (a missing page fails, it does not skip), and stops the app.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
ROOT="$PWD"

DB="${DB:-portico_e2e}"
PORT="${E2E_PORT:-7443}"
: "${PGHOST:?PGHOST is required}" "${PGPORT:?PGPORT is required}" "${PGUSER:?PGUSER is required}" "${PGPASSWORD:?PGPASSWORD is required}"
: "${PORTICO_APP_PASSWORD:?PORTICO_APP_PASSWORD is required}" "${PORTICO_AUTH_PASSWORD:?PORTICO_AUTH_PASSWORD is required (the portico_auth login setup.sh enabled; sign-in and claim run on it)}"
WORK="${E2E_WORK:-$(mktemp -d "${TMPDIR:-/tmp}/portico-e2e.XXXXXX")}"
mkdir -p "$WORK/keys" "$WORK/outbox"

# GUARD (same rule as tests/E2eProvision): this script writes known passwords into a database. It runs only
# against this machine and only against a database marked as a throwaway.
case "$PGHOST" in
  127.0.0.1|localhost|::1|/*) ;;
  *) echo "Refusing: PGHOST '$PGHOST' is not this machine." >&2; exit 2 ;;
esac
# The database must be one its creator marked as a throwaway (tests/E2eProvision checks the marker and refuses otherwise);
# the default name is the one setup.sh marks. There is no variable that overrides this.

umask 077   # the accounts file holds passwords and TOTP secrets: this user only
APP="Host=$PGHOST;Port=$PGPORT;Database=$DB;Username=portico_app;Password=$PORTICO_APP_PASSWORD"
# Sign-in and claim run on their own login-only role (migration 010), with its own password.
AUTH="Host=$PGHOST;Port=$PGPORT;Database=$DB;Username=portico_auth;Password=$PORTICO_AUTH_PASSWORD"
# The privileged connection string goes to the provisioner through the environment, never through argv.
export PORTICO_E2E_DB="Host=$PGHOST;Port=$PGPORT;Database=$DB;Username=$PGUSER;Password=$PGPASSWORD"

if [[ ! -f "$WORK/cert.pfx" ]]; then
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=localhost" \
    -addext "subjectAltName=DNS:localhost,DNS:*.localhost" \
    -keyout "$WORK/key.pem" -out "$WORK/cert.pem" >/dev/null 2>&1
  openssl pkcs12 -export -inkey "$WORK/key.pem" -in "$WORK/cert.pem" -out "$WORK/cert.pfx" -passout pass:e2e >/dev/null 2>&1
fi

dotnet build "$ROOT/src/Portico.Api" -v q --nologo >/dev/null
# The app runs from a copy under $WORK, not from bin/Debug: on a machine where several worktrees serve their own app, a
# "stop the app" aimed at another worktree's src/Portico.Api/bin/Debug/... path must not match this one.
mkdir -p "$WORK/app" && cp -R "$ROOT/src/Portico.Api/bin/Debug/net10.0/." "$WORK/app/"
dotnet run --project "$ROOT/tests/E2eProvision" -- --keys "$WORK/keys" --port "$PORT" --out "$WORK/accounts.json"

# The specs sign the same three staff accounts in again and again within minutes, which the real per-staff ceiling
# (60 a minute) would refuse. The ceiling itself is proven in the dotnet suite (StaffRateLimitTests) and its message in
# the spec by a stubbed 429; here it is lifted so the suite measures the pages, not the limiter.
ASPNETCORE_ENVIRONMENT=Development \
Limits__StaffRequestsPerMinute=5000 \
RateLimit__Auth__PerIpPerMinute=100000 \
RateLimit__Auth__PerEmailPerMinute=1000 \
Invitations__PerBusinessCooldownSeconds=0 \
ASPNETCORE_URLS="https://127.0.0.1:$PORT" \
ASPNETCORE_Kestrel__Certificates__Default__Path="$WORK/cert.pfx" \
ASPNETCORE_Kestrel__Certificates__Default__Password=e2e \
DataProtection__KeysPath="$WORK/keys" \
ConnectionStrings__App="$APP" \
ConnectionStrings__Auth="$AUTH" \
Public__BaseUrlTemplate="https://{tenant}.localhost:$PORT" \
Mail__OutboxPath="$WORK/outbox" \
  dotnet "$WORK/app/Portico.Api.dll" >"$WORK/app.log" 2>&1 &
APP_PID=$!
trap 'kill "$APP_PID" 2>/dev/null || true' EXIT

for _ in $(seq 1 60); do
  curl -ksf -o /dev/null "https://lakeforest.localhost:$PORT/api/public/forms/commercial_registration" && break
  kill -0 "$APP_PID" 2>/dev/null || { echo "app exited; log: $WORK/app.log" >&2; tail -20 "$WORK/app.log" >&2; exit 1; }
  sleep 1
done

cd "$ROOT/tests"
export PORTICO_BASE_URL="https://lakeforest.localhost:$PORT"
export PORTICO_TEST_ACCOUNTS="$WORK/accounts.json"
export DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/$DB"
export PORTICO_STRICT_SURFACES=1
export PORTICO_OUTBOX_PATH="$WORK/outbox"   # where the app writes the claim invitations it sends (the tests read them from here)
# The app is served with a throwaway self-signed certificate: the harness (surface probes included) accepts it, on a loopback host only.
export PORTICO_IGNORE_HTTPS_ERRORS=1
if [[ -n "${E2E_COMMAND:-}" ]]; then
  # A command to run against the served app instead of Playwright. It gets its own shell, not eval in this one.
  bash -c "$E2E_COMMAND"
else
  npx playwright test -c scripts/playwright.local.config.ts "$@"
fi
