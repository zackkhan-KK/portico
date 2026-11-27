#!/bin/bash
# Serves the checkout the way the CI app job does (W6's bin/serve-app.sh: Kestrel over HTTPS against a database built from the migrations and the seed), checks
# the count probe (W6's bin/count-probe.sh), then runs the public-intake e2e specs against it. Playwright's output goes to its OWN directory (PW_OUTPUT), so the
# round-1 evidence under artifacts/w2/w2.2/round1-review/e2e/playwright-output is never overwritten.
#
# usage: artifacts/w2/w2.2/round3/scripts/run.sh [playwright grep args]
# env:   PGHOST PGPORT PGUSER PGPASSWORD  a superuser on a THROWAWAY server (it creates a database and alters two roles' passwords)
#        SERVE_APP / COUNT_PROBE          paths of W6's scripts (default bin/serve-app.sh and bin/count-probe.sh; from w6/followup-1 until it merges)
#        PORT (7444), WORK (a temp dir), PW_OUTPUT (artifacts/w2/w2.4/final/e2e-output)
# The names are the ones CI sets: PORTICO_BODY_DEADLINE_SECONDS, PORTICO_ATTACH_ROOT, DATABASE_URL, and for the scan worker PORTICO_SCANNER_PASSWORD.
cd "$(dirname "$0")/../../../../.." || exit 1
ROOT="$PWD"
: "${PGHOST:?set PGHOST, PGPORT, PGUSER, PGPASSWORD}"
SERVE_APP="${SERVE_APP:-bin/serve-app.sh}"
COUNT_PROBE="${COUNT_PROBE:-bin/count-probe.sh}"
PORT="${PORT:-7444}"
WORK="${WORK:-$(mktemp -d "${TMPDIR:-/tmp}/portico-run.XXXXXX" | sed "s,//,/,g")}"
PW_OUTPUT="${PW_OUTPUT:-$ROOT/artifacts/w2/w2.4/final/e2e-output}"
export APPDB="portico_run_$$"
export PORTICO_BODY_DEADLINE_SECONDS="${PORTICO_BODY_DEADLINE_SECONDS:-20}"
export PORTICO_SCANNER_PASSWORD="${PORTICO_SCANNER_PASSWORD:-portico_scanner_run_pw}"
LOG="$WORK/serve.log"

# the second login: sign-in (portico_auth, migration 010). W6's serve-app.sh sets only the app's; the app refuses to start without ConnectionStrings:Auth.
export PORTICO_AUTH_PASSWORD="${PORTICO_AUTH_PASSWORD:-portico_auth_run_pw}"
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_auth login password '$PORTICO_AUTH_PASSWORD'" \
  || { echo "portico_auth does not exist yet in this cluster: apply the migrations once (setup.sh)" >&2; exit 1; }
export ConnectionStrings__Auth="Host=${PGHOST};Port=${PGPORT:-5432};Database=$APPDB;Username=portico_auth;Password=$PORTICO_AUTH_PASSWORD"
# the third login: the scan worker. The role is created by migration 011; its password is environment provisioning, like the app's.
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "alter role portico_scanner login password '$PORTICO_SCANNER_PASSWORD'" \
  || { echo "portico_scanner does not exist yet in this cluster: apply the migrations once (setup.sh) or add the alter role to serve-app.sh after its migrations" >&2; exit 1; }
export ConnectionStrings__Scanner="Host=${PGHOST};Port=${PGPORT:-5432};Database=$APPDB;Username=portico_scanner;Password=$PORTICO_SCANNER_PASSWORD"
# NO clamd in this run, on purpose: the worker is on and every scan fails closed, so the fixture documents stay pending. What this run proves is that the app starts with the worker
# and the scanner login, serves the public form and the request-limit specs while the worker keeps failing, and logs its passes. It does NOT prove a file is scanned or released:
# that is proved against a real clamd by artifacts/w2/w2.4/scripts/flows-on-main-harness.sh and real-clamd-paths.sh, and by the dotnet tests with a fake daemon.
export Scanner__Worker__IntervalSeconds=5

"$SERVE_APP" "$ROOT" "$PORT" "$WORK" > "$LOG" 2>&1 &
APP_PID=$!
trap 'kill $APP_PID 2>/dev/null; wait $APP_PID 2>/dev/null' EXIT
for i in $(seq 1 120); do
  curl -sk -o /dev/null --resolve "lakeforest.localhost:$PORT:127.0.0.1" "https://lakeforest.localhost:$PORT/register/commercial_registration" && break
  sleep 3
done

export DATABASE_URL="postgresql://${PGUSER}:${PGPASSWORD}@${PGHOST}:${PGPORT:-5432}/$APPDB"
export PORTICO_ATTACH_ROOT="$WORK/attachments"
"$COUNT_PROBE" "$LOG" "$PORTICO_ATTACH_ROOT"
echo "probe exit $?"
grep -E "scan worker|Scan pass|scanner|Scanner" "$LOG" | head -5
SPECS=("$@")
[ "${#SPECS[@]}" -eq 0 ] && SPECS=(request-limits.spec.ts public-attachments.spec.ts)
cd tests || exit 1
PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_STRICT_SURFACES=1 PORTICO_IGNORE_HTTPS_ERRORS=1 \
  timeout 500 npx playwright test -c ../artifacts/w2/w2.2/round1-review/e2e/playwright.local.config.ts --project=e2e \
  --output "$PW_OUTPUT" "${SPECS[@]}" --reporter=list
status=$?
echo "worker lines in the serve log:"; grep -cE "Scan pass|scan pass" "$LOG"
exit $status
