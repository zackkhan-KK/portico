#!/usr/bin/env bash
# Runs ONE Playwright spec many times against an app this script serves (bin/serve-app.sh on a THROWAWAY Postgres you give it), the way the CI app job serves it.
# Two modes, because a worker-scoped cache makes `--repeat-each` blind to anything that happens once per worker process (a cold browser launch, a probe's first call):
#   bin/flake-probe.sh --repeat N  <spec> [playwright args]   one process, `--repeat-each N` (the in-worker repeat)
#   bin/flake-probe.sh --fresh  N  <spec> [playwright args]   N separate `playwright test` processes, each a fresh worker (what the first test of a CI run is)
# env: PGHOST PGPORT PGUSER PGPASSWORD (a superuser on a throwaway Postgres 16), PORT (default 7471), LOG (write the record there, in its final form)
# Output: one line per run (passed / flaky / failed, with the duration) and a summary; first line `git rev-parse HEAD`. It stops only the app it started.
set -u
cd "$(dirname "$0")/.." || exit 1
mode="${1:?--repeat N | --fresh N}"; n="${2:?count}"; spec="${3:?spec file under tests/}"; shift 3
PORT="${PORT:-7471}"; W="$(mktemp -d "${TMPDIR:-/tmp}/flake-probe.XXXXXX")"
export APPDB="portico_flake_$PORT" PORTICO_PORT="$PORT" PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_BODY_DEADLINE_SECONDS=20 CI=true
export PORTICO_OUTBOX_PATH="$W/app/outbox" PORTICO_ATTACH_ROOT="$W/app/attachments" DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/$APPDB"
dotnet build src/Portico.Api -c Release --nologo > "$W/build.log" 2>&1 || { tail -8 "$W/build.log"; exit 1; }
bin/serve-app.sh "$PWD" "$PORT" "$W/app" > "$W/app.log" 2>&1 &
spid=$!
kill_tree() { local p=$1 c; for c in $(pgrep -P "$p" 2>/dev/null); do kill_tree "$c"; done; kill "$p" 2>/dev/null; return 0; }
trap 'kill_tree $spid' EXIT
for i in $(seq 1 240); do
  kill -0 "$spid" 2>/dev/null || { echo "serve exited"; tail -20 "$W/app.log"; exit 1; }
  bin/ready-status.sh "$(curl -sk -o /dev/null -w '%{http_code}' "$PORTICO_BASE_URL/api/staff/submissions" || echo 000)" && break
  sleep 1
done
rec() {
  # FLAKE_STAMP/FLAKE_LABEL: for a tree that is a `git archive` of another commit (the "before the fix" runs), whose sha is then the stamp and whose label says so.
  echo "${FLAKE_STAMP:-$(git rev-parse HEAD)}"
  [[ -n "${FLAKE_LABEL:-}" ]] && echo "tree: $FLAKE_LABEL"
  echo "mode $mode $n; spec $spec; args: $*; node $(node -v); $(nproc 2>/dev/null || sysctl -n hw.ncpu) cpus"
  ok=0; flaky=0; bad=0
  if [[ "$mode" == --repeat ]]; then
    ( cd tests && npx playwright test --project=e2e "$spec" --repeat-each "$n" --reporter=list "$@" 2>&1 | sed -E 's/\x1b\[[0-9;]*m//g' | grep -E "^\s+(✘|-)|passed|failed|flaky|skipped|Test timeout|Error:" | sed -E 's/^( +[0-9]+ )\[e2e\] › /\1/' | cut -c1-200 )
  else
    for i in $(seq 1 "$n"); do
      out="$( cd tests && npx playwright test --project=e2e "$spec" --reporter=list "$@" 2>&1 | sed -E 's/\x1b\[[0-9;]*m//g' )"
      line="$(echo "$out" | grep -E "^\s+[0-9]+ (passed|failed|flaky|skipped)" | tr -s ' ' | tr '\n' ' ')"
      echo "run $i: $line"
      echo "$out" | grep -E "^\s+(✓|✘|-) " | sed -E 's/\[e2e\] › e2e\/[a-z0-9.-]+ › //; s/:[0-9]+:[0-9]+ › / /' | cut -c1-150
      echo "$out" | grep -E "Test timeout|tearing down|Error:" | head -3 | cut -c1-200
    done
  fi
}
if [[ -n "${LOG:-}" ]]; then rec "$@" 2>&1 | sed -E "s#$PWD#<repo>#g; s#$W#<tmp>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#postgresql://[^@]*@#postgresql://<credentials>@#g" > "$LOG"; tail -25 "$LOG"; else rec "$@"; fi
