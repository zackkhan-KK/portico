#!/bin/bash
# W2.8 item 2: the scanner PROCESS (the built binary, --role scanner, Production) against two REAL clamd daemons: one with AlertEncrypted, one without.
#   docker run --rm -d --name portico-w24-clamd     -p 127.0.0.1:55310:3310 -e CLAMD_CONF_AlertEncrypted=yes clamav/clamav-debian:stable      (CLAMD_ON_PORT, 55310)
#   docker run --rm -d --name portico-w28-clamd-off -p 127.0.0.1:55311:3310                                   clamav/clamav-debian:stable      (CLAMD_OFF_PORT, 55311)
# Needs the app built (dotnet build src/Portico.Api). The scanner's database is deliberately unreachable: the startup canary runs BEFORE any database connection, so what is
# observed is the canary's own outcome. With the daemon that lacks the option the process must exit 1 with the canary's reason on stderr; with the daemon that has it, the process
# must get PAST the canary (it logs "Scanner startup canary passed") and only then stop, on the database it cannot reach.
# Exit 0 only when both are so.
ROOT="$(cd "$(dirname "$0")/../../../.." && pwd)"
DLL="$ROOT/src/Portico.Api/bin/Debug/net10.0/Portico.Api.dll"
[ -f "$DLL" ] || { echo "build first: dotnet build src/Portico.Api ($DLL)"; exit 2; }
run() { # run <label> <port>
  local work; work="$(mktemp -d "${TMPDIR:-/tmp}/w28-canary.XXXXXX")"; chmod 700 "$work"
  ConnectionStrings__Scanner="Host=127.0.0.1;Port=1;Database=none;Username=portico_scanner;Password=none;Timeout=2" \
  ASPNETCORE_ENVIRONMENT=Production Attachments__RootPath="$work/attachments" Scanner__Clamd__Endpoint="tcp://127.0.0.1:$2" \
    timeout 90 dotnet "$DLL" --role scanner > "$work/out.txt" 2> "$work/err.txt"
  local status=$?
  echo "== $1 (clamd on port $2): exit $status"
  echo "-- stderr:"; cut -c1-300 "$work/err.txt" | head -6
  echo "-- stdout (canary lines):"; grep -i "startup canary" "$work/out.txt" | cut -c1-300
  RUN_STATUS=$status; RUN_ERR="$(cat "$work/err.txt")"; RUN_OUT="$(cat "$work/out.txt")"
}
ok=1
for p in "${CLAMD_ON_PORT:-55310}" "${CLAMD_OFF_PORT:-55311}"; do CLAMD_PORT=$p python3 "$ROOT/artifacts/w2/w2.4/scripts/clamd_ping.py" --wait 150 >/dev/null || { echo "clamd on $p does not answer"; exit 2; }; done
run "clamd WITHOUT AlertEncrypted" "${CLAMD_OFF_PORT:-55311}"
if [ "$RUN_STATUS" -eq 1 ] && grep -q "AlertEncrypted" <<<"$RUN_ERR" && ! grep -q "canary passed" <<<"$RUN_OUT"; then echo "OK: refused to start, reason names AlertEncrypted"; else echo "RED: the scanner did not refuse for the canary's reason"; ok=0; fi
run "clamd WITH AlertEncrypted" "${CLAMD_ON_PORT:-55310}"
if grep -q "Scanner startup canary passed" <<<"$RUN_OUT"; then echo "OK: got past the canary"; else echo "RED: the scanner did not get past the canary against a clamd that has the option"; ok=0; fi
[ "$ok" -eq 1 ]
