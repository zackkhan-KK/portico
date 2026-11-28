#!/usr/bin/env bash
# Supervisor reproduction of the CI app job: the served app in ledger mode, the authz and e2e projects, then skips:check.
# It runs against this script's own --rm Postgres 16 container, which it marks as a throwaway cluster and stops at the end.
# Usage: served-ledger.sh <trial-checkout> <run-name> <pg-port> <app-port>
# Every text log starts with `git rev-parse HEAD` of the checkout. served.json is tied to it by head.txt and summary.txt line 1.
# Rebuilt 28 Nov from the uncommitted TMPDIR original (lost in a reboot).
set -uo pipefail
D="$1"; RUN="$2"; PGP="$3"; AP="$4"; OUT="$D/artifacts/supervisor/$RUN"; NAME="portico-repro-$RUN"
PW=$(openssl rand -hex 16)
mkdir -p "$OUT"; cd "$D"
HEAD=$(git rev-parse HEAD); echo "$HEAD" > "$OUT/head.txt"; echo "head $HEAD" > "$OUT/summary.txt"
stamp() { local f="$1"; shift; { echo "$HEAD"; echo "\$ $*"; } > "$f"; "$@" >> "$f" 2>&1; }
note() { echo "$*" >> "$OUT/summary.txt"; }

# Not stamped with the command line: it carries the throwaway password.
{ echo "$HEAD"; echo "\$ docker run --rm -d --name $NAME -p 127.0.0.1:$PGP:5432 -e POSTGRES_PASSWORD=<redacted> postgres:16"; } > "$OUT/docker-run.log"
docker run --rm -d --name "$NAME" -p "127.0.0.1:$PGP:5432" -e POSTGRES_PASSWORD="$PW" postgres:16 >> "$OUT/docker-run.log" 2>&1 \
  || { note "DOCKER RUN FAILED on $PGP; nothing measured"; exit 9; }
for _ in $(seq 1 60); do docker exec "$NAME" pg_isready -U postgres -q && break; sleep 1; done
export PGHOST=127.0.0.1 PGPORT=$PGP PGUSER=postgres PGPASSWORD=$PW APPDB=portico_ci_app
export PORTICO_PORT=$AP PORTICO_BASE_URL=https://lakeforest.localhost:$AP PORTICO_IGNORE_HTTPS_ERRORS=1
export DATABASE_URL=postgresql://postgres:$PW@127.0.0.1:$PGP/portico_ci_app
# serve-guard: serve-app.sh refuses an unmarked cluster. Mark ONLY this script's own container, as CI marks its service.
stamp "$OUT/mark.log" docker exec "$NAME" psql -U postgres -d postgres -qc "comment on database postgres is 'portico:e2e-throwaway-cluster'"
stamp "$OUT/build.log" dotnet build src/Portico.Api -c Release --nologo; note "build exit=$?"
WORK=$(mktemp -d "${TMPDIR:-/tmp}/served.XXXXXX")
{ echo "$HEAD"; } > "$OUT/app.log"
bin/serve-app.sh "$D" "$AP" "$WORK" >> "$OUT/app.log" 2>&1 &
pid=$!
export PORTICO_OUTBOX_PATH=$WORK/outbox
ready=0
for i in $(seq 1 240); do
  kill -0 $pid 2>/dev/null || break
  code=$(curl -sk -o /dev/null -w '%{http_code}' "$PORTICO_BASE_URL/api/staff/submissions" || true)
  if [ "${code:-000}" != 000 ] && [ "$code" -lt 500 ]; then ready=1; note "app answers $code after ${i}s"; break; fi
  sleep 1
done
if [ $ready = 1 ]; then
  if [ -d tests/E2eProvision ]; then
    PORTICO_E2E_DB="Host=127.0.0.1;Port=$PGP;Database=$APPDB;Username=postgres;Password=$PW" \
      stamp "$OUT/provision.log" dotnet run --project tests/E2eProvision -- --keys "$WORK/keys" --port "$AP" --out "$WORK/accounts.json"
    note "provision exit=$?"; export PORTICO_TEST_ACCOUNTS=$WORK/accounts.json
  fi
  cd tests; linked=0; [ -e node_modules ] || { ln -s "$(git -C "$D" worktree list --porcelain | awk '/^worktree /{print $2; exit}')/tests/node_modules" node_modules; linked=1; }
  CI=true npx playwright test --project=authz --project=e2e --reporter=json > "$OUT/served.json" 2> "$OUT/served-stderr.txt"; note "playwright exit=$?"
  node -e 'const s=require(process.argv[1]).stats;console.log(JSON.stringify(s))' "$OUT/served.json" >> "$OUT/summary.txt"
  stamp "$OUT/skips-check.out" npm run -s skips:check -- "$OUT/served.json"; note "skips:check exit=$?"
  grep -E '^skip ledger|::error' "$OUT/skips-check.out" >> "$OUT/summary.txt"
  [ $linked = 1 ] && rm -f node_modules
  cd "$D"
else
  note "APP NOT READY; nothing measured"; tail -40 "$OUT/app.log" >> "$OUT/summary.txt"
fi
# Stop only this script's own app: its children by parent pid, then the pid itself.
pkill -P $pid 2>/dev/null; kill $pid 2>/dev/null
docker stop "$NAME" > /dev/null 2>&1
cat "$OUT/summary.txt"
