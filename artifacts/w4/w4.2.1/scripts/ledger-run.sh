#!/usr/bin/env bash
# The served ledger-mode run, the way CI does it, on a Postgres this run creates and removes itself.
#
#   artifacts/w3/w3.2/scripts/ledger-run.sh <checkout> <out-dir, relative to the checkout> <serve-port> <work-dir>
#
# 1. starts a throwaway `docker run --rm` Postgres 16 on a port Docker picks (127.0.0.1 only), named portico-ledger-<pid>;
# 2. bin/serve-app.sh serves the checkout (Release, HTTPS) against its own database in that container;
# 3. tests/E2eProvision makes the accounts; Playwright runs authz + e2e with CI=true;
# 4. skips:check (before), skips:write, skips:check (after);
# 5. the exit trap stops the app and stops the container (--rm removes it). Nothing is dropped and no role is altered outside the
#    cluster this run created. No other container is touched.
# Every log's first line is the head SHA.
set -uo pipefail
CHECKOUT="${1:?checkout}"; OUTREL="${2:?out dir}"; PORT="${3:?serve port}"; WORK="${4:?work dir}"
cd "$CHECKOUT" || exit 2
OUT="$PWD/$OUTREL"
mkdir -p "$OUT" "$WORK"
HEAD=$(git rev-parse HEAD)
NAME="portico-ledger-$$"
export PGPASSWORD="ledger-$$-pw" PGUSER=postgres PGHOST=127.0.0.1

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
[[ "$PGPORT" =~ ^[0-9]+$ ]] || { echo "ledger-run: could not read the container's published port (got '$PGPORT')" >&2; exit 3; }
ready=""
for i in $(seq 1 60); do docker exec -e PGPASSWORD="$PGPASSWORD" "$NAME" psql -X -q -U postgres -d postgres -c 'select 1' >/dev/null 2>&1 && { ready=1; break; }; sleep 1; done
[[ -n "$ready" ]] || { echo "ledger-run: the container $NAME did not answer within 60 s" >&2; exit 3; }
# This run created the cluster, so it is the one to mark it, and it marks THIS container by `docker exec`, never "whatever answers on PGHOST:PGPORT" (bin/serve-app.sh refuses a server that
# was not marked as a throwaway: bin/throwaway-guard.sh). The container is fresh by construction (docker run just above).
. bin/throwaway-guard.sh
docker exec -e PGPASSWORD="$PGPASSWORD" "$NAME" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres -c "comment on database postgres is '$THROWAWAY_CLUSTER_MARKER'" || exit 3
export APPDB=portico_ledger

{
  echo "$HEAD"
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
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
  echo "CI=true PORTICO_BASE_URL=$PORTICO_BASE_URL (ledger mode: not strict; accounts provisioned)"
  npx playwright test --project=authz --project=e2e
} > "$OUT/run.log" 2>&1
gzip -c test-results/results.json > "$OUT/results.json.gz"
grep -E "^\s+[0-9]+ (passed|failed|skipped|did not run|flaky)" "$OUT/run.log"

{ echo "$HEAD"; echo "--- before: skips:check against the committed ledger"; npm run skips:check -- test-results/results.json 2>&1 | tail -40; } > "$OUT/skips-check-before.log" 2>&1
npm run skips:write -- test-results/results.json > "$OUT/skips-write.log" 2>&1
{ echo "$HEAD"; npm run skips:check -- test-results/results.json 2>&1 | tail -8; } > "$OUT/skips-check.log" 2>&1
git diff -- expected-skips.json > "$OUT/ledger-diff.patch"
# The records are written in their final form: local paths become <repo> / <work> / <home> and this machine's LAN address $LAN, here, by this script (never by hand afterwards).
LAN="$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || hostname -I 2>/dev/null | awk '{print $1}')"
for f in "$OUT"/*.log "$OUT"/*.patch; do
  [[ -f "$f" ]] || continue
  sed -E "s#$(printf '%s' "$PWD" | sed 's/[.[\*^$]/\\&/g')#<repo>#g; s#$(printf '%s' "$WORK" | sed 's/[.[\*^$]/\\&/g')#<work>#g; s#/(private/)?var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g${LAN:+; s#$(printf '%s' "$LAN" | sed 's/\./\\./g')#\$LAN#g}" "$f" > "$f.norm" && mv "$f.norm" "$f"
done
cut -c1-250 "$OUT/skips-check.log"
