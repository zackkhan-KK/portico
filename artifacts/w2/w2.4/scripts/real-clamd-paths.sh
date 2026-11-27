#!/bin/bash
# The infected path and the clamd-down path against the REAL clamd, through the public form and the staff API (real-clamd-paths.spec.ts), on the same rig as
# flows-on-main-harness.sh: main's harness serves the w2.4 app (git archive), the scan worker is on, ClamAV is a container this script's caller started.
#
# usage: artifacts/w2/w2.4/scripts/real-clamd-paths.sh <main extract> <app extract> <out dir>
# env: PGHOST PGPORT PGUSER PGPASSWORD (superuser on a throwaway server); CLAMD_CONTAINER (portico-w24-clamd, started with
#      docker run --rm -d --name portico-w24-clamd -p 127.0.0.1:55310:3310 -e CLAMD_CONF_AlertEncrypted=yes clamav/clamav-debian:stable; since W2.7 the daemon
#      runs with AlertEncrypted, as deploy must: docs/RUN-THE-BUILD.md), CLAMD_PORT (55310), PORT (7467)
# The worker loop is set to 3 s so the spec waits seconds, not the 15 s default; the spec stops and restarts the clamd container itself.
SCRIPTS="$(cd "$(dirname "$0")" && pwd)"
MAIN="$(cd "$1" && pwd)"; APP="$(cd "$2" && pwd)"; OUT="$3"
: "${PGHOST:?set PGHOST, PGPORT, PGUSER, PGPASSWORD}"
PORT="${PORT:-7467}"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/w24-clamd.XXXXXX" | sed 's,//,/,g')"
mkdir -p "$OUT"
export APPDB="w24_clamd_$$"
export PORTICO_BODY_DEADLINE_SECONDS=20
export Scanner__Clamd__Endpoint="tcp://127.0.0.1:${CLAMD_PORT:-55310}"
export Scanner__Clamd__EncryptedCanary=true      # the scanner process checks at start that this clamd has AlertEncrypted (W2.8); the rig runs Development, where it is opt-in
export Scanner__Clamd__TimeoutSeconds=5
export Scanner__Worker__IntervalSeconds=3
export PORTICO_BASE_URL="https://lakeforest.localhost:$PORT"
export PORTICO_IGNORE_HTTPS_ERRORS=1
export DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:${PGPORT:-5432}/$APPDB"
export PORTICO_ATTACH_ROOT="$WORK/attachments"
export PORTICO_OUTBOX_PATH="$WORK/outbox"
export PORTICO_TEST_ACCOUNTS="$WORK/accounts.json"
export CLAMD_SCRIPTS="$SCRIPTS"
export EICAR_DOCX="$WORK/eicar.docx"

python3 "$SCRIPTS/clamd_ping.py" --wait 120 --eicar-in-pdf | tee "$OUT/clamd-before.txt" || exit 1
python3 "$SCRIPTS/eicar_docx.py" "$EICAR_DOCX" --ask-clamd | tee -a "$OUT/clamd-before.txt"

cd "$MAIN" || exit 1
bin/serve-app.sh "$APP" "$PORT" "$WORK" > "$OUT/serve.log" 2>&1 &
APP_PID=$!
SCANNER_PID=""
trap 'kill $SCANNER_PID 2>/dev/null; kill $APP_PID 2>/dev/null; wait $APP_PID 2>/dev/null' EXIT
for i in $(seq 1 240); do
  kill -0 $APP_PID 2>/dev/null || { echo "the serve script exited before the app answered"; tail -40 "$OUT/serve.log"; exit 1; }
  code="$(curl -sk -o /dev/null -w '%{http_code}' --resolve "lakeforest.localhost:$PORT:127.0.0.1" "$PORTICO_BASE_URL/api/staff/submissions" || true)"
  bin/ready-status.sh "${code:-000}" && { echo "the app answers $code"; break; }
  sleep 1
done
SCANNER_PID="$("$SCRIPTS/start-scanner-process.sh" "$APP" "$WORK" "$OUT/scanner.log")" || exit 1
echo "the scanner process is up (pid $SCANNER_PID), separate from the web process"
PORTICO_E2E_DB="Host=$PGHOST;Port=${PGPORT:-5432};Database=$APPDB;Username=$PGUSER;Password=$PGPASSWORD" \
  dotnet run --project tests/E2eProvision -- --keys "$WORK/keys" --port "$PORT" --out "$PORTICO_TEST_ACCOUNTS" 2>&1 | tail -2
cp "$SCRIPTS/real-clamd-paths.spec.ts" tests/e2e/real-clamd-paths.spec.ts
cd tests || exit 1
CI=true PORTICO_STRICT_SURFACES=1 timeout 900 npx playwright test --project=e2e --output "$OUT/pw-output" --reporter=list e2e/real-clamd-paths.spec.ts 2>&1 | tee "$OUT/run.log" | tail -30
status=${PIPESTATUS[0]}
rm -f e2e/real-clamd-paths.spec.ts
echo "audit trail of the documents (action, detail):"
psql -X -At -d "$APPDB" -c "select entity_id, action, coalesce(after->>'detail','') from audit_event where action like 'document.%' order by id" | tee "$OUT/audit-trail.txt"
grep -E "Scan pass|scan pass|The scan pass failed|failed closed" "$OUT/scanner.log" | cut -c1-200 | tee "$OUT/worker-log-lines.txt"
kill $SCANNER_PID 2>/dev/null
exit $status
