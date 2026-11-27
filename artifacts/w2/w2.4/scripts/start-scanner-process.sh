#!/bin/bash
# Starts the scanner as a process of its own (same binary as the web app, --role scanner) for a rig that serves the app with main's bin/serve-app.sh.
#   start-scanner-process.sh <app checkout dir> <work dir serve-app.sh was given> <log file>      prints the pid on stdout
# serve-app.sh (patched by artifacts/w2/w2.4/serve-app-scanner-role.patch, until W6 takes it) writes the scanner login to <work>/scanner.connection instead of exporting it
# into the web process, which now refuses to start with it. Needs the app built in Release (serve-app.sh does that). The env of the caller passes through
# (Scanner__Clamd__Endpoint, Scanner__Worker__IntervalSeconds, ...).
APP="$1"; WORK="$2"; LOG="$3"
for i in $(seq 1 120); do [ -s "$WORK/scanner.connection" ] && break; sleep 1; done
[ -s "$WORK/scanner.connection" ] || { echo "no scanner.connection in $WORK: is serve-app.sh patched?" >&2; exit 1; }
ConnectionStrings__Scanner="$(cat "$WORK/scanner.connection")" ASPNETCORE_ENVIRONMENT=Development Attachments__RootPath="$WORK/attachments" \
  dotnet "$APP/src/Portico.Api/bin/Release/net10.0/Portico.Api.dll" --role scanner > "$LOG" 2>&1 &
pid=$!
for i in $(seq 1 90); do grep -q "Listening for scan wakes" "$LOG" && break; kill -0 $pid 2>/dev/null || break; sleep 1; done
grep -q "Listening for scan wakes" "$LOG" || { echo "the scanner process did not come up:" >&2; tail -8 "$LOG" >&2; exit 1; }
echo $pid
