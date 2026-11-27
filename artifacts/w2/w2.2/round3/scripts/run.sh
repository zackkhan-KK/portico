#!/bin/bash
# Serves the checkout the way the CI app job does (W6's bin/serve-app.sh: Kestrel over HTTPS against a database built from the migrations and the seed), checks
# the count probe (W6's bin/count-probe.sh), then runs the public-intake e2e specs against it. Playwright's output goes to its OWN directory (PW_OUTPUT), so the
# round-1 evidence under artifacts/w2/w2.2/round1-review/e2e/playwright-output is never overwritten.
#
# usage: artifacts/w2/w2.2/round3/scripts/run.sh [playwright grep args]
# env:   PGHOST PGPORT PGUSER PGPASSWORD  a superuser on a THROWAWAY server (it creates a database and alters the logins' passwords)
#        MAIN_SCRIPTS_REF                the main commit whose bin/serve-app.sh and bin/count-probe.sh are used (default 4f323b2: the merge that made serve-app.sh provision the
#                                        auth and scanner logins). They are taken from THAT COMMIT with git archive, never from a working copy, and their sha256 is printed.
#        SERVE_APP / COUNT_PROBE         override the two paths (a run that must use something else says so here, and the sha256 printed is of what was used)
#        PORT (7444), WORK (a temp dir), PW_OUTPUT (artifacts/w2/w2.4/final/e2e-output)
# The names are the ones CI sets: PORTICO_BODY_DEADLINE_SECONDS, PORTICO_ATTACH_ROOT, DATABASE_URL, and for the logins PORTICO_AUTH_PASSWORD and PORTICO_SCANNER_PASSWORD.
cd "$(dirname "$0")/../../../../.." || exit 1
ROOT="$PWD"
: "${PGHOST:?set PGHOST, PGPORT, PGUSER, PGPASSWORD}"
MAIN_SCRIPTS_REF="${MAIN_SCRIPTS_REF:-4f323b2}"
if [ -z "${SERVE_APP:-}" ] || [ -z "${COUNT_PROBE:-}" ]; then
  MAIN_DIR="$(mktemp -d "${TMPDIR:-/tmp}/main-scripts.XXXXXX")"
  git -C "$ROOT" archive "$MAIN_SCRIPTS_REF" bin tests/fixtures/serve-othercity.sql | tar -x -C "$MAIN_DIR" || { echo "cannot read main's scripts at $MAIN_SCRIPTS_REF" >&2; exit 1; }
  # main's serve-app.sh exports the scanner login into the WEB process, which now refuses to start with it (gap 21c). W6 owns serve-app.sh; until it takes this change the run applies it
  # to the archived copy: the login goes to $WORK/scanner.connection instead, and this script starts the scanner process with it.
  if [ -z "${SERVE_APP:-}" ]; then
    echo "  sha256 $(shasum -a 256 "$MAIN_DIR/bin/serve-app.sh" | cut -d' ' -f1)  bin/serve-app.sh as committed at $MAIN_SCRIPTS_REF"
    patch -s "$MAIN_DIR/bin/serve-app.sh" < "$ROOT/artifacts/w2/w2.4/serve-app-scanner-role.patch" || { echo "the serve-app patch does not apply" >&2; exit 1; }
    echo "  (patched with artifacts/w2/w2.4/serve-app-scanner-role.patch)"
  fi
  SERVE_APP="${SERVE_APP:-$MAIN_DIR/bin/serve-app.sh}"
  COUNT_PROBE="${COUNT_PROBE:-$MAIN_DIR/bin/count-probe.sh}"
fi
echo "main's scripts: commit $(git -C "$ROOT" rev-parse "$MAIN_SCRIPTS_REF")"
echo "  sha256 $(shasum -a 256 "$SERVE_APP" | cut -d' ' -f1)  bin/serve-app.sh"
echo "  sha256 $(shasum -a 256 "$COUNT_PROBE" | cut -d' ' -f1)  bin/count-probe.sh"
PORT="${PORT:-7444}"
WORK="${WORK:-$(mktemp -d "${TMPDIR:-/tmp}/portico-run.XXXXXX" | sed "s,//,/,g")}"
PW_OUTPUT="${PW_OUTPUT:-$ROOT/artifacts/w2/w2.4/final/e2e-output}"
export APPDB="portico_run_$$"
export PORTICO_BODY_DEADLINE_SECONDS="${PORTICO_BODY_DEADLINE_SECONDS:-20}"
LOG="$WORK/serve.log"

# The sign-in and scan-worker logins are provisioned by main's serve-app.sh itself (it alters each role's password after the migrations and exports ConnectionStrings:Auth and
# ConnectionStrings:Scanner); this script only names the passwords.
export PORTICO_AUTH_PASSWORD="${PORTICO_AUTH_PASSWORD:-portico_auth_run_pw}"
export PORTICO_SCANNER_PASSWORD="${PORTICO_SCANNER_PASSWORD:-portico_scanner_run_pw}"
# NO clamd in this run, on purpose: the worker is on and every scan fails closed, so the fixture documents stay pending. What this run proves is that the app starts with the worker
# and the scanner login, serves the public form and the request-limit specs while the worker keeps failing, and logs its passes. It does NOT prove a file is scanned or released:
# that is proved against a real clamd by artifacts/w2/w2.4/scripts/flows-on-main-harness.sh and real-clamd-paths.sh, and by the dotnet tests with a fake daemon.
export Scanner__Worker__IntervalSeconds=5

"$SERVE_APP" "$ROOT" "$PORT" "$WORK" > "$LOG" 2>&1 &
APP_PID=$!
SCANNER_PID=""
trap 'kill $SCANNER_PID 2>/dev/null; kill $APP_PID 2>/dev/null; wait $APP_PID 2>/dev/null' EXIT
for i in $(seq 1 120); do
  curl -sk -o /dev/null --resolve "lakeforest.localhost:$PORT:127.0.0.1" "https://lakeforest.localhost:$PORT/register/commercial_registration" && break
  sleep 3
done

# The scanner as a process of its own (same binary, --role scanner), started once the web process has built the app and the database: it holds the scanner login and nothing else.
for i in $(seq 1 60); do [ -s "$WORK/scanner.connection" ] && break; sleep 1; done
SCANNER_LOG="$WORK/scanner.log"
ConnectionStrings__Scanner="$(cat "$WORK/scanner.connection")" ASPNETCORE_ENVIRONMENT=Development Attachments__RootPath="$WORK/attachments" Scanner__Worker__IntervalSeconds=5 \
  dotnet "$ROOT/src/Portico.Api/bin/Release/net10.0/Portico.Api.dll" --role scanner > "$SCANNER_LOG" 2>&1 &
SCANNER_PID=$!
for i in $(seq 1 60); do grep -q "Listening for scan wakes" "$SCANNER_LOG" && break; sleep 1; done
grep -q "Listening for scan wakes" "$SCANNER_LOG" && echo "scanner process up (pid $SCANNER_PID): $(grep -c 'Scanner role check passed' "$SCANNER_LOG") role check, listening" || { echo "the scanner process did not come up:"; tail -5 "$SCANNER_LOG"; }

export DATABASE_URL="postgresql://${PGUSER}:${PGPASSWORD}@${PGHOST}:${PGPORT:-5432}/$APPDB"
export PORTICO_ATTACH_ROOT="$WORK/attachments"
"$COUNT_PROBE" "$LOG" "$PORTICO_ATTACH_ROOT"
echo "probe exit $?"
grep -E "scan worker|Scan pass|scanner|Scanner" "$LOG" | head -5
SPECS=("$@")
[ "${#SPECS[@]}" -eq 0 ] && SPECS=(request-limits.spec.ts public-attachments.spec.ts)
cd tests || exit 1
PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_STRICT_SURFACES=1 PORTICO_IGNORE_HTTPS_ERRORS=1 \
  timeout "${PW_TIMEOUT:-500}" npx playwright test -c ../artifacts/w2/w2.2/round1-review/e2e/playwright.local.config.ts --project=e2e \
  --output "$PW_OUTPUT" "${SPECS[@]}" --reporter=list
status=$?
echo "scan passes in the SCANNER process's log: $(grep -cE "Scan pass|scan pass" "$SCANNER_LOG"); the web process's log mentions the scanner login: $(grep -ciE "scanner_run_pw|portico_scanner" "$LOG") time(s)"
exit $status
