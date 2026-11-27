#!/usr/bin/env bash
# F1's attachment test against an app that HAS a scan worker, with the worker's loop at one second so that a file is scanned within a second of the POST:
# the old assertion ("both documents are `pending` right after the POST", main's spec) against the new one (pending or clean, and a download refused unless clean).
# Harness: `git archive HEAD` (this checkout's tests/, bin/serve-app.sh with the scanner and auth logins, tests/E2eProvision). App: `git archive w2.4-scanner`.
# Scanner: a real ClamAV container (portico-w6proof-clamd2, started and removed here). W2's harness driver is artifacts/w2/w2.4/scripts/flows-on-main-harness.sh on that branch.
#   artifacts/w6/serve-roles/scripts/f1-race.sh <old|new> <repeat> <out file>
# env: PGHOST PGPORT PGUSER PGPASSWORD  a superuser on a THROWAWAY Postgres 16
set -u
cd "$(dirname "$0")/../../../.." || exit 1
variant="${1:?old|new}"; repeat="${2:?repeat}"; OUT="${3:?out file}"
: "${PGHOST:?set PGHOST, PGPORT, PGUSER, PGPASSWORD}"
T="$(mktemp -d "${TMPDIR:-/tmp}/f1-race.XXXXXX")"; mkdir -p "$T/harness" "$T/app" "$T/out"
git archive HEAD | tar -x -C "$T/harness"
git archive w2.4-scanner | tar -x -C "$T/app"
if [[ "$variant" == old ]]; then git show main:tests/e2e/flows/f1-public-registration.spec.ts > "$T/harness/tests/e2e/flows/f1-public-registration.spec.ts"; fi
ln -s "$PWD/tests/node_modules" "$T/harness/tests/node_modules"
git show w2.4-scanner:artifacts/w2/w2.4/scripts/flows-on-main-harness.sh > "$T/harness-driver.sh"; chmod +x "$T/harness-driver.sh"

docker rm -f portico-w6proof-clamd2 > /dev/null 2>&1
docker run -d --name portico-w6proof-clamd2 -p 127.0.0.1:55311:3310 clamav/clamav-debian:stable > /dev/null || exit 1
for _ in $(seq 1 90); do
  python3 -c "
import socket,sys
try:
    s=socket.create_connection(('127.0.0.1',55311),2); s.sendall(b'zPING\0'); sys.exit(0 if s.recv(10).startswith(b'PONG') else 1)
except OSError: sys.exit(1)" && break
  sleep 3
done

export SCANNER_ENDPOINT=tcp://127.0.0.1:55311 Scanner__Worker__IntervalSeconds=1 PORT=7467 STRICT=1
export PORTICO_AUTH_PASSWORD=race_auth_throwaway_pw PORTICO_SCANNER_PASSWORD=race_scanner_throwaway_pw
"$T/harness-driver.sh" "$T/harness" "$T/app" "$T/out" e2e/flows/f1-public-registration.spec.ts -g "both attachments are stored against the one registration" --repeat-each "$repeat" > "$T/driver.log" 2>&1
rc=$?
docker rm -f portico-w6proof-clamd2 > /dev/null 2>&1
psql -X -q -d postgres -c "drop database if exists $(grep -oE 'w24_flows_[0-9]+' "$T/out/serve.log" | head -1)" > /dev/null 2>&1

{
  git rev-parse HEAD
  echo "app: w2.4-scanner $(git rev-parse w2.4-scanner)"
  [[ "$variant" == old ]] && echo "spec: main's tests/e2e/flows/f1-public-registration.spec.ts at $(git rev-parse main) (the assertion BEFORE the change)" || echo "spec: this checkout's (the assertion AFTER the change)"
  echo "sha256 $(shasum -a 256 "$T/harness/tests/e2e/flows/f1-public-registration.spec.ts" | cut -d' ' -f1)  tests/e2e/flows/f1-public-registration.spec.ts (as run)"
  echo "sha256 $(shasum -a 256 bin/serve-app.sh | cut -d' ' -f1)  bin/serve-app.sh"
  echo "worker loop 1 s (Scanner__Worker__IntervalSeconds=1), real ClamAV, the test repeated $repeat times in one run, STRICT"
  echo; echo "### scan worker in the app's log"
  grep -E "Scan pass" "$T/out/serve.log" | sed -E 's/^[^ ]* //' | sort | uniq -c | sort -rn | head -4
  echo; echo "### result"
  grep -E "^\s+(✓|✘|-)|^\s+[0-9]+ (passed|failed|skipped|flaky)" "$T/out/run.log" | sed -E 's/ \([0-9.]+m?s\)//; s/^ +[0-9]+ \[e2e\] › //' | cut -c1-200
  echo; echo "### the failures' reason"
  grep -E "scan status of a fresh upload|expect\(|Expected|Received" "$T/out/run.log" | sed -E "s#$T#<tmp>#g" | sort | uniq -c | sort -rn | head -6 | cut -c1-200
  echo; echo "driver exit=$rc"
} > "$OUT"
cat "$OUT"
