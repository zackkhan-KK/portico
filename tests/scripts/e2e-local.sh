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

DB="${DB:-portico}"
PORT="${E2E_PORT:-7443}"
: "${PGHOST:?PGHOST is required}" "${PGPORT:?PGPORT is required}" "${PGUSER:?PGUSER is required}" "${PGPASSWORD:?PGPASSWORD is required}"
: "${PORTICO_APP_PASSWORD:?PORTICO_APP_PASSWORD is required}"
WORK="${E2E_WORK:-$(mktemp -d "${TMPDIR:-/tmp}/portico-e2e.XXXXXX")}"
mkdir -p "$WORK/keys"

# GUARD (same rule as tests/E2eProvision): this script writes known passwords into a database. It runs only
# against this machine and only against a throwaway database name, unless PORTICO_E2E_CONFIRM=1 says otherwise.
case "$PGHOST" in
  127.0.0.1|localhost|::1|/*) ;;
  *) echo "Refusing: PGHOST '$PGHOST' is not this machine." >&2; exit 2 ;;
esac
case "$DB" in
  portico|portico_e2e|portico_w42|portico_test) ;;
  *) [[ "${PORTICO_E2E_CONFIRM:-}" == "1" ]] || { echo "Refusing: database '$DB' is not a throwaway name. Set PORTICO_E2E_CONFIRM=1 to say you mean it." >&2; exit 2; } ;;
esac
umask 077   # the accounts file holds passwords and TOTP secrets: this user only
APP="Host=$PGHOST;Port=$PGPORT;Database=$DB;Username=portico_app;Password=$PORTICO_APP_PASSWORD"
# The privileged connection string goes to the provisioner through the environment, never through argv.
export PORTICO_E2E_DB="Host=$PGHOST;Port=$PGPORT;Database=$DB;Username=$PGUSER;Password=$PGPASSWORD"

if [[ ! -f "$WORK/cert.pfx" ]]; then
  openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=localhost" \
    -addext "subjectAltName=DNS:localhost,DNS:*.localhost" \
    -keyout "$WORK/key.pem" -out "$WORK/cert.pem" >/dev/null 2>&1
  openssl pkcs12 -export -inkey "$WORK/key.pem" -in "$WORK/cert.pem" -out "$WORK/cert.pfx" -passout pass:e2e >/dev/null 2>&1
fi

dotnet build "$ROOT/src/Portico.Api" -v q --nologo >/dev/null
dotnet run --project "$ROOT/tests/E2eProvision" -- --keys "$WORK/keys" --port "$PORT" --out "$WORK/accounts.json"

ASPNETCORE_ENVIRONMENT=Development \
ASPNETCORE_URLS="https://127.0.0.1:$PORT" \
ASPNETCORE_Kestrel__Certificates__Default__Path="$WORK/cert.pfx" \
ASPNETCORE_Kestrel__Certificates__Default__Password=e2e \
DataProtection__KeysPath="$WORK/keys" \
ConnectionStrings__App="$APP" \
  dotnet "$ROOT/src/Portico.Api/bin/Debug/net10.0/Portico.Api.dll" >"$WORK/app.log" 2>&1 &
APP_PID=$!
trap 'kill "$APP_PID" 2>/dev/null || true' EXIT

for _ in $(seq 1 60); do
  curl -ksf -o /dev/null "https://lakeforest.localhost:$PORT/api/public/forms/commercial_registration" && break
  kill -0 "$APP_PID" 2>/dev/null || { echo "app exited; log: $WORK/app.log" >&2; tail -20 "$WORK/app.log" >&2; exit 1; }
  sleep 1
done

cd "$ROOT/tests"
PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" \
PORTICO_TEST_ACCOUNTS="$WORK/accounts.json" \
DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/$DB" \
PORTICO_STRICT_SURFACES=1 \
  bash -c 'if [[ -n "${E2E_COMMAND:-}" ]]; then eval "$E2E_COMMAND"; else npx playwright test -c scripts/playwright.local.config.ts "$@"; fi' _ "$@"
