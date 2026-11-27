#!/usr/bin/env bash
# The CI app job, on your machine, in the workflow's own order: build, serve (bin/serve-app.sh), ready (bin/ready-status.sh), count probe (bin/count-probe.sh),
# provision test accounts (W4's tests/E2eProvision), the specs in ledger mode (CI=true), then the expected-skip ledger check.
#   bin/ci-local.sh [--port N] [--log FILE] [--skips-write]
#   --port N        the port the app is served on (default 7443)
#   --log FILE      write the run's record to FILE in its final form: first line `git rev-parse HEAD`, then the sha256 of the files the run depends on, paths as <repo>/<tmp>
#   --skips-write   run `npm run skips:write` before `skips:check` (to regenerate tests/expected-skips.json from this run; review the diff)
# env: PGHOST PGPORT PGUSER PGPASSWORD  a SUPERUSER connection to a THROWAWAY Postgres 16 (default 127.0.0.1:5432 postgres/postgres). The script creates a database
#      portico_ci_<port> and bin/serve-app.sh marks it as a throwaway; nothing else on the server is touched. bin/serve-app.sh REFUSES a server that is not on this machine and one that
#      was not marked as a throwaway CLUSTER by whoever created it: run `bin/mark-throwaway-cluster.sh` (same PG* env) once on a Postgres you just started to be thrown away.
#      This script does not mark the server itself on purpose (a marker set by the script that is pointed at the server marks nothing); no variable overrides the refusal.
# Needs: dotnet, node (npm ci done in tests/), psql, openssl, curl. It stops only the processes it started.
# Exit: 0 the ledger check passed; the exit code of `skips:check` otherwise; 1 the build or the app did not come up.
set -u
cd "$(dirname "$0")/.." || exit 1
port=7443; log=""; mode=check
while [[ $# -gt 0 ]]; do
  case "$1" in
    --port) port="${2:?--port needs a value}"; shift 2 ;;
    --log) log="${2:?--log needs a file}"; shift 2 ;;
    --skips-write) mode=skips-write; shift ;;
    -h|--help) sed -n '2,15p' "$0"; exit 0 ;;
    *) echo "unknown argument: $1" >&2; exit 64 ;;
  esac
done
export PGHOST="${PGHOST:-127.0.0.1}" PGPORT="${PGPORT:-5432}" PGUSER="${PGUSER:-postgres}" PGPASSWORD="${PGPASSWORD:-postgres}"
W="$(mktemp -d "${TMPDIR:-/tmp}/ci-local.XXXXXX")"
export APPDB="portico_ci_$port" PORTICO_PORT="$port" PORTICO_BASE_URL="https://lakeforest.localhost:$port" PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_BODY_DEADLINE_SECONDS=20 CI=true
export DATABASE_URL="postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/$APPDB"
export PORTICO_OUTBOX_PATH="$W/app/outbox" PORTICO_ATTACH_ROOT="$W/app/attachments"
unset PORTICO_STRICT_SURFACES PORTICO_TEST_ACCOUNTS

dotnet build src/Portico.Api -c Release --nologo > "$W/build.log" 2>&1 || { echo "build failed:" >&2; tail -8 "$W/build.log" >&2; exit 1; }
bin/serve-app.sh "$PWD" "$port" "$W/app" > "$W/app.log" 2>&1 &
spid=$!
kill_tree() { local p=$1 c; for c in $(pgrep -P "$p" 2>/dev/null); do kill_tree "$c"; done; kill "$p" 2>/dev/null; return 0; }
trap 'kill_tree $spid' EXIT
code=000
for i in $(seq 1 240); do
  if ! kill -0 "$spid" 2>/dev/null; then echo "the serve script exited before the app answered:" >&2; tail -20 "$W/app.log" >&2; exit 1; fi
  code="$(curl -sk -o /dev/null -w '%{http_code}' "$PORTICO_BASE_URL/api/staff/submissions" || true)"
  bin/ready-status.sh "${code:-000}" && break
  sleep 1
done
bin/ready-status.sh "${code:-000}" || { echo "the app did not become ready (last status ${code:-none})" >&2; tail -20 "$W/app.log" >&2; exit 1; }

run() {
  git rev-parse HEAD
  for f in .github/workflows/portico-tests.yml bin/serve-app.sh bin/ci-local.sh tests/expected-skips.json tests/expected-probe-unverified.txt tests/fixtures/surfaces.ts; do
    echo "sha256 $(shasum -a 256 "$f" | cut -d' ' -f1)  $f"
  done
  echo "the CI app job in the workflow's order: serve (bin/serve-app.sh), ready (bin/ready-status.sh, answered $code after ${i}s), count probe, provision accounts, specs (CI=true, ledger mode), skips:check"
  echo; echo "### count probe"
  bin/count-probe.sh --expected-unverified tests/expected-probe-unverified.txt "$W/app.log" "$PORTICO_ATTACH_ROOT"; echo "exit=$?"
  echo; echo "### provision test accounts"
  PORTICO_E2E_DB="Host=$PGHOST;Port=$PGPORT;Database=$APPDB;Username=$PGUSER;Password=$PGPASSWORD" \
    dotnet run --project tests/E2eProvision -- --keys "$W/app/keys" --port "$port" --out "$W/accounts.json" 2>&1 | tail -1
  export PORTICO_TEST_ACCOUNTS="$W/accounts.json"
  echo; echo "### authz + e2e"
  ( cd tests && npx playwright test --project=authz --project=e2e 2>&1 | grep -E "^  [0-9]+ (passed|failed|skipped|flaky)|✘" | sed -E 's/ \([0-9.]+m?s\)//' | tail -10
    if [[ "$mode" == skips-write ]]; then echo "### skips:write"; npm run -s skips:write -- test-results/results.json 2>&1 | tail -1 | cut -c1-100; fi
    echo "### skips:check"; npm run -s skips:check -- test-results/results.json 2>&1 | tail -6; echo "skips:check exit=${PIPESTATUS[0]}" )
}
scrub() { sed -E "s#$PWD#<repo>#g; s#$W#<tmp>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#/private/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#postgresql://[^@]*@#postgresql://<credentials>@#g"; }
if [[ -n "$log" ]]; then run 2>&1 | scrub > "$log"; tail -12 "$log"; else run 2>&1 | scrub; fi
rc="$(grep -E '^skips:check exit=' "${log:-/dev/null}" 2>/dev/null | tail -1 | sed 's/.*=//')"
exit "${rc:-0}"
