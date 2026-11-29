#!/usr/bin/env bash
# Playwright e2e specs against a SERVED app, on a Postgres this run creates and removes itself. Modelled on artifacts/w4/w4.2.2/scripts/repeat-run.sh.
#
#   artifacts/w4/totp-replay.1/scripts/e2e-run.sh <out-dir, relative to the checkout> <serve-port> <work-dir> <spec file under tests/> <test title (grep)|-> <repeat-each>
#
# docker run --rm postgres:16 on a loopback port Docker picks (never 5432); bin/serve-app.sh serves THIS checkout against it; tests/E2eProvision makes the
# accounts; Playwright runs the named spec (and only the tests whose title matches, unless the title is '-'), --repeat-each=N, --retries=0 (a failure is a
# failure, not a flaky pass), CI=true. The exit trap stops the app and the container.
#
# BEFORE the specs run, the provisioner is proved to clear the spent TOTP step: it runs once, every staff row is given a spent step far ahead of any real
# clock, it runs AGAIN (every account gets a new secret), and no staff row may still hold a step. That proves tests/E2eProvision/Program.cs, which no unit
# test can reach (it is a top-level program). Its result is the first thing in provision.log.
#
# The tests/node_modules symlink (to the primary checkout's install, same Playwright version) exists only for the run and is removed by the exit trap,
# so the working tree stays clean for the runners that refuse a dirty tree. Every log's first line is the head SHA.
set -uo pipefail
OUTREL="${1:?out dir}"; PORT="${2:?serve port}"; WORK="${3:?work dir}"; SPEC="${4:?spec file under tests/}"; GREP="${5:?test title or -}"; REPEAT="${6:?repeat-each}"
cd "$(git rev-parse --show-toplevel)" || exit 2
ROOT="$PWD"
OUT="$PWD/$OUTREL"
mkdir -p "$OUT" "$WORK"
HEAD=$(git rev-parse HEAD)
NAME="portico-e2e-$$"
export PGPASSWORD="e2e-$$-pw" PGUSER=postgres PGHOST=127.0.0.1

LINKED=""
if [ ! -e tests/node_modules ]; then
  PRIMARY="$(git worktree list --porcelain | awk '/^worktree /{print $2; exit}')"
  [ -d "$PRIMARY/tests/node_modules" ] || { echo "no tests/node_modules here or in $PRIMARY" >&2; exit 5; }
  ln -s "$PRIMARY/tests/node_modules" tests/node_modules && LINKED=1
fi

docker run --rm -d --name "$NAME" -p 127.0.0.1::5432 -e POSTGRES_PASSWORD="$PGPASSWORD" postgres:16 > "$WORK/container.id" || exit 3
APP=""
cleanup() {
  [ -n "$APP" ] && kill "$APP" 2>/dev/null
  [ -n "$APP" ] && wait "$APP" 2>/dev/null
  docker stop "$NAME" >/dev/null 2>&1
  [ -n "$LINKED" ] && rm -f "$ROOT/tests/node_modules"   # absolute: by exit the script has cd-ed into tests/
}
trap cleanup EXIT
PGPORT=$(docker port "$NAME" 5432/tcp | head -1 | awk -F: '{print $NF}'); export PGPORT
[ "$PGPORT" != "5432" ] || { echo "refusing: Docker gave this container port 5432" >&2; exit 4; }
for i in $(seq 1 60); do psql -X -q -d postgres -c 'select 1' >/dev/null 2>&1 && break; sleep 1; done
bin/mark-throwaway-cluster.sh > "$WORK/mark.log" 2>&1 || { cat "$WORK/mark.log" >&2; exit 6; }
export APPDB=portico_e2e_totp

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

export PORTICO_E2E_DB="Host=$PGHOST;Port=$PGPORT;Database=$APPDB;Username=$PGUSER;Password=$PGPASSWORD"
provision() { dotnet run --project tests/E2eProvision -- --keys "$WORK/keys" --port "$PORT" --out "$WORK/accounts.json"; }
{
  echo "$HEAD"
  provision || { echo "RESULT: provisioning failed"; exit 7; }
  staff=$(psql -X -At -d "$APPDB" -c "select count(*) from staff_user")
  psql -X -q -d "$APPDB" -c "update staff_user set mfa_last_used_step = 99999999999"
  spent=$(psql -X -At -d "$APPDB" -c "select count(*) from staff_user where mfa_last_used_step = 99999999999")
  echo "staff rows: $staff; given a spent step: $spent"
  provision || { echo "RESULT: second provisioning failed"; exit 7; }
  left=$(psql -X -At -d "$APPDB" -c "select count(*) from staff_user where mfa_last_used_step is not null")
  echo "staff rows still holding a spent step after the second provisioning: $left"
  if [ "$staff" -gt 0 ] && [ "$staff" = "$spent" ] && [ "$left" = "0" ]; then echo "RESULT: provisioning clears the spent step"; else echo "RESULT: PROVISIONING DID NOT CLEAR THE SPENT STEP"; exit 8; fi
} > "$OUT/provision.log" 2>&1
tail -1 "$OUT/provision.log"
grep -q 'RESULT: provisioning clears the spent step' "$OUT/provision.log" || exit 8

cd tests || exit 2
export CI=true PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_TEST_ACCOUNTS="$WORK/accounts.json" \
  DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/$APPDB" PORTICO_OUTBOX_PATH="$WORK/outbox" PORTICO_TOTP_STATE="$WORK/totp-state.json"
GREPARG=(); [ "$GREP" != "-" ] && GREPARG=(-g "$GREP")
{
  echo "$HEAD"
  echo "CI=true, --retries=0, --repeat-each=$REPEAT, spec: $SPEC, test: $GREP"
  npx playwright test --project=e2e "$SPEC" "${GREPARG[@]}" --repeat-each="$REPEAT" --retries=0 --reporter=list
  echo "exit: $?"
} > "$OUT/run.log" 2>&1
grep -E "^\s+[0-9]+ (passed|failed|skipped|did not run|flaky)|^exit:" "$OUT/run.log"
grep -q '^exit: 0$' "$OUT/run.log"
