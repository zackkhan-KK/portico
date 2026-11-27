#!/bin/bash
# Proves MAIN's e2e flows (F1, F6, a11y-sweep) against the W2 app, without merging anything: the harness (main's tests/, bin/ and tests/E2eProvision) comes from a
# `git archive` of main, the app that is served comes from a `git archive` of w2.4-scanner, and the scan worker runs against a real clamd.
#
# usage: artifacts/w2/w2.4/scripts/flows-on-main-harness.sh <main checkout dir> <app checkout dir> <out dir> [playwright args...]
#   <main checkout dir>  an extract of `git archive main` WITH bin/serve-app.sh patched by artifacts/w2/w2.4/serve-app-scanner-role.patch (until W6 applies it: the scanner login
#                        goes to a file, not into the web process) and
#                        tests/node_modules in place (npm ci, or a link to an install of the same package-lock.json)
#   <app checkout dir>   an extract of `git archive w2.4-scanner` (what is built and served)
# env: PGHOST PGPORT PGUSER PGPASSWORD (a superuser on a THROWAWAY server), SCANNER_ENDPOINT (clamd, default tcp://127.0.0.1:55310), PORT (7466), STRICT (1: a missing surface fails)
MAIN="$(cd "$1" && pwd)"; APP="$(cd "$2" && pwd)"; OUT="$3"; shift 3
: "${PGHOST:?set PGHOST, PGPORT, PGUSER, PGPASSWORD}"
PORT="${PORT:-7466}"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/w24-flows.XXXXXX" | sed 's,//,/,g')"
mkdir -p "$OUT"
export APPDB="w24_flows_$$"
export PORTICO_BODY_DEADLINE_SECONDS=20
export Scanner__Clamd__Endpoint="${SCANNER_ENDPOINT:-tcp://127.0.0.1:55310}"
export PORTICO_BASE_URL="https://lakeforest.localhost:$PORT"
export PORTICO_IGNORE_HTTPS_ERRORS=1
export DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:${PGPORT:-5432}/$APPDB"
export PORTICO_ATTACH_ROOT="$WORK/attachments"
export PORTICO_OUTBOX_PATH="$WORK/outbox"
export PORTICO_TEST_ACCOUNTS="$WORK/accounts.json"

cd "$MAIN" || exit 1
bin/serve-app.sh "$APP" "$PORT" "$WORK" > "$OUT/serve.log" 2>&1 &
APP_PID=$!
SCANNER_PID=""
trap 'kill $SCANNER_PID 2>/dev/null; kill $APP_PID 2>/dev/null; wait $APP_PID 2>/dev/null' EXIT
for i in $(seq 1 240); do
  kill -0 $APP_PID 2>/dev/null || { echo "the serve script exited before the app answered"; tail -40 "$OUT/serve.log"; exit 1; }
  code="$(curl -sk -o /dev/null -w '%{http_code}' --resolve "lakeforest.localhost:$PORT:127.0.0.1" "$PORTICO_BASE_URL/api/staff/submissions" || true)"
  bin/ready-status.sh "${code:-000}" && { echo "the app answers $code after about $((i))s"; break; }
  sleep 1
done
SCANNER_PID="$("$(cd "$(dirname "$0")" && pwd)/start-scanner-process.sh" "$APP" "$WORK" "$OUT/scanner.log")" || exit 1
echo "the scanner process is up (pid $SCANNER_PID), separate from the web process"
bin/count-probe.sh "$OUT/serve.log" "$PORTICO_ATTACH_ROOT" | tee "$OUT/count-probe.log"
grep -E "Listening for scan wakes|Scanner role check" "$OUT/scanner.log" | head -5

PORTICO_E2E_DB="Host=$PGHOST;Port=${PGPORT:-5432};Database=$APPDB;Username=$PGUSER;Password=$PGPASSWORD" \
  dotnet run --project tests/E2eProvision -- --keys "$WORK/keys" --port "$PORT" --out "$PORTICO_TEST_ACCOUNTS" 2>&1 | tee "$OUT/provision.log" | tail -5

cd tests || exit 1
SPECS=("$@")
[ "${#SPECS[@]}" -eq 0 ] && SPECS=(e2e/flows/f1-public-registration.spec.ts e2e/flows/f6-screen-reader.spec.ts e2e/a11y-sweep.spec.ts)
CI=true PORTICO_STRICT_SURFACES="${STRICT:-1}" timeout 900 npx playwright test --project=e2e --output "$OUT/pw-output" --reporter=list,json "${SPECS[@]}" 2>&1 | tee "$OUT/run.log" | tail -80
status=${PIPESTATUS[0]}
cp test-results/results.json "$OUT/results.json" 2>/dev/null
echo "pending documents after the run, and what the scan worker did:"
psql -X -At -d "$APPDB" -c "select scan_status, count(*) from submission_document group by 1 order by 1" | tee "$OUT/documents-by-scan-status.txt"
grep -c "Scan pass" "$OUT/scanner.log"
exit $status
