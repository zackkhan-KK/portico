#!/usr/bin/env bash
# Supervisor reproduction of a trial merge: setup.sh twice, the full mutation gate, dotnet, and the Playwright harness.
# It runs against this script's own --rm Postgres 16 container, which it marks as a throwaway cluster and stops at the end.
# Usage: trial-repro.sh <trial-checkout> <run-name> <pg-port>
# Every text log starts with `git rev-parse HEAD` of the checkout. JSON and TRX outputs are tied to it by head.txt and summary.txt line 1.
# Rebuilt 28 Nov from the uncommitted TMPDIR original (lost in a reboot), so supervisor evidence now comes from a committed script.
set -uo pipefail
D="$1"; RUN="$2"; PORT="$3"; OUT="$D/artifacts/supervisor/$RUN"; NAME="portico-repro-$RUN"
PW=$(openssl rand -hex 16)
mkdir -p "$OUT"; cd "$D"
HEAD=$(git rev-parse HEAD); echo "$HEAD" > "$OUT/head.txt"; echo "head $HEAD" > "$OUT/summary.txt"
# stamp <log> <cmd...>: the log's first line is HEAD, its second the command; returns the command's exit code.
stamp() { local f="$1"; shift; { echo "$HEAD"; echo "\$ $*"; } > "$f"; "$@" >> "$f" 2>&1; }
note() { echo "$*" >> "$OUT/summary.txt"; }

docker run --rm -d --name "$NAME" -p "127.0.0.1:$PORT:5432" -e POSTGRES_PASSWORD="$PW" postgres:16 > /dev/null \
  || { note "DOCKER RUN FAILED on $PORT; nothing measured"; exit 9; }
for _ in $(seq 1 60); do docker exec "$NAME" pg_isready -U postgres -q && break; sleep 1; done
# serve-guard: setup.sh and the gate refuse an unmarked cluster. Mark ONLY this script's own container.
docker exec "$NAME" psql -U postgres -d postgres -qc "comment on database postgres is 'portico:e2e-throwaway-cluster'"
export PGHOST=127.0.0.1 PGPORT=$PORT PGUSER=postgres PGPASSWORD=$PW
psql -Atq -c 'select 1' postgres > /dev/null 2>&1 \
  || { note "postgres on $PORT not reachable; nothing measured"; docker stop "$NAME" > /dev/null 2>&1; exit 9; }
stamp "$OUT/postgres-version.txt" psql -At -c 'select version()' postgres

stamp "$OUT/setup.log" ./setup.sh; note "setup.sh exit=$?"
stamp "$OUT/setup-rerun.log" ./setup.sh; note "setup.sh rerun exit=$?"

if [ -x db/tests/mutation_gate.sh ]; then
  stamp "$OUT/gate-full.out" db/tests/mutation_gate.sh --require-full --out-root "$OUT/gate-full"; note "full gate exit=$?"
  grep -E '^==> [0-9]+ mutants|control ' "$OUT/gate-full.out" >> "$OUT/summary.txt"
fi

stamp "$OUT/build.log" dotnet build Portico.slnx; note "build exit=$?"
stamp "$OUT/dotnet.log" dotnet test Portico.slnx --no-build --logger "trx;LogFileName=$OUT/api-tests.trx"; note "dotnet test exit=$?"
grep -E 'Passed!|Failed!' "$OUT/dotnet.log" >> "$OUT/summary.txt"

cd tests; linked=0; [ -e node_modules ] || { ln -s "$(git -C "$D" worktree list --porcelain | awk '/^worktree /{print $2; exit}')/tests/node_modules" node_modules; linked=1; }
npx playwright test --reporter=json > "$OUT/harness.json" 2> "$OUT/harness-stderr.txt"; note "playwright exit=$?"
node -e 'const r=require(process.argv[1]);console.log(JSON.stringify(r.stats))' "$OUT/harness.json" >> "$OUT/summary.txt" 2>&1
[ $linked = 1 ] && rm -f node_modules
docker stop "$NAME" > /dev/null
note DONE
