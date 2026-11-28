#!/bin/bash
# W2.8, W2.9 and W2.9.1: the scanner PROCESS (the built binary, --role scanner, Production) against four REAL clamd daemons.
#   docker run --rm -d --name portico-w24-clamd      -p 127.0.0.1:55310:3310 -e CLAMD_CONF_AlertEncrypted=yes                                  clamav/clamav-debian:stable   (CLAMD_ON_PORT, 55310)
#   docker run --rm -d --name portico-w28-clamd-off  -p 127.0.0.1:55311:3310                                                                  clamav/clamav-debian:stable   (CLAMD_OFF_PORT, 55311)
#   docker run --rm -d --name portico-w29-clamd-noarc -p 127.0.0.1:55313:3310 -e CLAMD_CONF_AlertEncrypted=yes -e CLAMD_CONF_ScanArchive=no     clamav/clamav-debian:stable   (CLAMD_NOARCHIVE_PORT, 55313)
#   docker run --rm -d --name portico-w291-clamd-noarcalert -p 127.0.0.1:55314:3310 -e CLAMD_CONF_AlertEncryptedDoc=yes -e CLAMD_CONF_AlertEncryptedArchive=no   clamav/clamav-debian:stable   (CLAMD_NOARCHALERT_PORT, 55314)
#       (archive scanning is ON, and it is the alert for an encrypted ARCHIVE that is off; AlertEncryptedDoc, not AlertEncrypted, so the result does not depend on the order clamd reads its settings)
# Needs the app built (dotnet build src/Portico.Api). The scanner's database is deliberately unreachable: the startup canaries run BEFORE any database connection, so what is observed is the
# canaries' own outcome:
#   * no AlertEncrypted: exit 1, stderr names AlertEncrypted and ScanPDF and says exactly "it said: stream: OK" (the PDF canary, asked first);
#   * AlertEncrypted on but archive scanning off: exit 1, stderr names ScanArchive and says "it said: stream: OK" (the archive canary: a PDF alone would have passed);
#   * AlertEncrypted on and archive scanning on, but AlertEncryptedArchive no (W2.9.1): exit 1, stderr names AlertEncryptedArchive and says "it said: stream: OK" (the archive canary again, by the other setting);
#   * AlertEncrypted on, archive scanning on: the process gets PAST both canaries ("Scanner startup canary passed") and only then stops, on the database it cannot reach.
# Exit 0 only when all four are so.
ROOT="$(cd "$(dirname "$0")/../../../.." && pwd)"
DLL="$ROOT/src/Portico.Api/bin/Debug/net10.0/Portico.Api.dll"
[ -f "$DLL" ] || { echo "build first: dotnet build src/Portico.Api ($DLL)"; exit 2; }
ON="${CLAMD_ON_PORT:-55310}"; OFF="${CLAMD_OFF_PORT:-55311}"; NOARC="${CLAMD_NOARCHIVE_PORT:-55313}"; NOARCALERT="${CLAMD_NOARCHALERT_PORT:-55314}"
run() { # run <label> <port>
  local work; work="$(mktemp -d "${TMPDIR:-/tmp}/w28-canary.XXXXXX")"; chmod 700 "$work"
  ConnectionStrings__Scanner="Host=127.0.0.1;Port=1;Database=none;Username=portico_scanner;Password=none;Timeout=2" \
  ASPNETCORE_ENVIRONMENT=Production Attachments__RootPath="$work/attachments" Scanner__Clamd__Endpoint="tcp://127.0.0.1:$2" \
    timeout 90 dotnet "$DLL" --role scanner > "$work/out.txt" 2> "$work/err.txt"
  local status=$?
  echo "== $1 (clamd on port $2): exit $status"
  echo "-- stderr:"; cut -c1-400 "$work/err.txt" | head -6
  echo "-- stdout (canary lines):"; grep -i "startup canary" "$work/out.txt" | cut -c1-300
  RUN_STATUS=$status; RUN_ERR="$(cat "$work/err.txt")"; RUN_OUT="$(cat "$work/out.txt")"
}
ok=1
for p in "$ON" "$OFF" "$NOARC" "$NOARCALERT"; do CLAMD_PORT=$p python3 "$ROOT/artifacts/w2/w2.4/scripts/clamd_ping.py" --wait 150 >/dev/null || { echo "clamd on $p does not answer"; exit 2; }; done
run "clamd WITHOUT AlertEncrypted" "$OFF"
if [ "$RUN_STATUS" -eq 1 ] && grep -q "AlertEncrypted" <<<"$RUN_ERR" && grep -q "ScanPDF" <<<"$RUN_ERR" && grep -q "it said: stream: OK" <<<"$RUN_ERR" && ! grep -q "canary passed" <<<"$RUN_OUT"; then
  echo "OK: refused to start; the reason names AlertEncrypted and ScanPDF and says 'it said: stream: OK'"
else echo "RED: the scanner did not refuse for the PDF canary's reason"; ok=0; fi
run "clamd with AlertEncrypted but WITHOUT archive scanning (ScanArchive no)" "$NOARC"
if [ "$RUN_STATUS" -eq 1 ] && grep -q "ScanArchive" <<<"$RUN_ERR" && grep -q "it said: stream: OK" <<<"$RUN_ERR" && ! grep -q "canary passed" <<<"$RUN_OUT"; then
  echo "OK: refused to start; the reason names ScanArchive and says 'it said: stream: OK'"
else echo "RED: the scanner did not refuse for the archive canary's reason"; ok=0; fi
run "clamd with archive scanning but AlertEncryptedArchive no" "$NOARCALERT"
if [ "$RUN_STATUS" -eq 1 ] && grep -q "AlertEncryptedArchive" <<<"$RUN_ERR" && grep -q "it said: stream: OK" <<<"$RUN_ERR" && ! grep -q "canary passed" <<<"$RUN_OUT"; then
  echo "OK: refused to start; the reason names AlertEncryptedArchive and says 'it said: stream: OK'"
else echo "RED: the scanner did not refuse for the archive canary's reason when AlertEncryptedArchive is off"; ok=0; fi
run "clamd WITH AlertEncrypted and archive scanning" "$ON"
if grep -q "Scanner startup canary passed" <<<"$RUN_OUT"; then echo "OK: got past both canaries"; else echo "RED: the scanner did not get past the canaries against a clamd configured as the docs say"; ok=0; fi
[ "$ok" -eq 1 ]
