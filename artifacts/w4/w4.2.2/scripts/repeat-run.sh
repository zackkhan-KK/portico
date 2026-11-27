#!/usr/bin/env bash
# One staff-queue test, repeated, against a served app, on a Postgres this run creates and removes itself.
#
#   artifacts/w4/w4.2.2/scripts/repeat-run.sh <checkout> <out-dir, relative to the checkout> <serve-port> <work-dir> <test title (grep)> <repeat-each>
#
# docker run --rm Postgres 16 on a port Docker picks (127.0.0.1 only); bin/serve-app.sh serves the checkout against it; tests/E2eProvision makes
# the accounts; Playwright runs ONLY the named test, --repeat-each=N, --retries=0 (a failure is a failure, not a flaky pass), CI=true.
# The exit trap stops the app and the container. Nothing is dropped and no role is altered outside the cluster this run created.
# Every log's first line is the head SHA.
set -uo pipefail
CHECKOUT="${1:?checkout}"; OUTREL="${2:?out dir}"; PORT="${3:?serve port}"; WORK="${4:?work dir}"; GREP="${5:?test title}"; REPEAT="${6:?repeat-each}"
cd "$CHECKOUT" || exit 2
OUT="$PWD/$OUTREL"
mkdir -p "$OUT" "$WORK"
HEAD=$(git rev-parse HEAD)
NAME="portico-repeat-$$"
export PGPASSWORD="repeat-$$-pw" PGUSER=postgres PGHOST=127.0.0.1

docker run --rm -d --name "$NAME" -p 127.0.0.1::5432 -e POSTGRES_PASSWORD="$PGPASSWORD" postgres:16 > "$WORK/container.id" || exit 3
APP=""
cleanup() {
  [ -n "$APP" ] && kill "$APP" 2>/dev/null
  [ -n "$APP" ] && wait "$APP" 2>/dev/null
  docker stop "$NAME" >/dev/null 2>&1
}
trap cleanup EXIT
PGPORT=$(docker port "$NAME" 5432/tcp | head -1 | awk -F: '{print $NF}')
export PGPORT
for i in $(seq 1 60); do psql -X -q -d postgres -c 'select 1' >/dev/null 2>&1 && break; sleep 1; done
export APPDB=portico_repeat

{
  echo "$HEAD"
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | grep -v 'tests/node_modules' | wc -l | tr -d ' ')"
  echo "throwaway Postgres: container $NAME (docker run --rm, postgres:16) on 127.0.0.1:$PGPORT"
  echo "served by: bin/serve-app.sh $PWD $PORT $WORK  (database $APPDB)"
} > "$OUT/serve.log"
bin/serve-app.sh "$PWD" "$PORT" "$WORK" >> "$OUT/serve.log" 2>&1 &
APP=$!
for i in $(seq 1 300); do
  code=$(curl -sk -o /dev/null -w '%{http_code}' "https://lakeforest.localhost:$PORT/api/staff/submissions" || true)
  if [ "${code:-000}" != "000" ] && [ "${code:-000}" -lt 500 ]; then echo "the app answers $code after ${i}s" >> "$OUT/serve.log"; break; fi
  kill -0 "$APP" 2>/dev/null || { echo "the serve script exited" >> "$OUT/serve.log"; tail -30 "$OUT/serve.log"; exit 1; }
  sleep 1
done

PORTICO_E2E_DB="Host=$PGHOST;Port=$PGPORT;Database=$APPDB;Username=$PGUSER;Password=$PGPASSWORD" \
  dotnet run --project tests/E2eProvision -- --keys "$WORK/keys" --port "$PORT" --out "$WORK/accounts.json" > "$OUT/provision.log" 2>&1

cd tests || exit 2
export CI=true PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_TEST_ACCOUNTS="$WORK/accounts.json" \
  DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/$APPDB" PORTICO_OUTBOX_PATH="$WORK/outbox"
{
  echo "$HEAD"
  echo "CI=true, --retries=0, --repeat-each=$REPEAT, test: $GREP"
  npx playwright test --project=e2e e2e/staff-queue.spec.ts -g "$GREP" --repeat-each="$REPEAT" --retries=0 --reporter=list
} > "$OUT/run.log" 2>&1
grep -E "^\s+[0-9]+ (passed|failed|skipped|did not run|flaky)" "$OUT/run.log"
