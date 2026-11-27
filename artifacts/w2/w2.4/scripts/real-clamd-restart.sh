#!/bin/bash
# W2.9 (pilot-blocking): a REAL clamd container is restarted mid-run with AlertEncrypted off, and nothing is released as clean (tests/Portico.Api.Tests/RealClamdRestartTests.cs).
# The test owns the container (portico-w29-clamd on 127.0.0.1:55312) and a named volume for the signature database (portico-w29-clamdb, so a restart takes seconds and not a
# download); this script runs it with PORTICO_REAL_CLAMD_RESTART=1, prints what it said, REMOVES the container and the volume it made, and fails if the test did not actually run
# (without the variable the test returns at once, so a green with no "REAL-CLAMD-RESTART: running" line proves nothing).
# Needs docker and the clamav/clamav-debian:stable image; the dotnet suite's own Testcontainers database. No PG* environment needed.
cd "$(dirname "$0")/../../../.." || exit 2
TRX_DIR="$(mktemp -d "${TMPDIR:-/tmp}/w29-restart.XXXXXX")"
PORTICO_REAL_CLAMD_RESTART=1 dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~RealClamdRestartTests" --logger "console;verbosity=detailed" --results-directory "$TRX_DIR" 2>&1 | tee "$TRX_DIR/run.txt" | grep -E "REAL-CLAMD-RESTART|REAL-CLAMD-DOWN|Passed!|Failed!|Failed |Error Message|Assert|error" | cut -c1-300
status=${PIPESTATUS[0]}
docker rm -f portico-w29-clamd > /dev/null 2>&1
docker volume rm portico-w29-clamdb > /dev/null 2>&1
grep -q "REAL-CLAMD-RESTART: running" "$TRX_DIR/run.txt" || { echo "RED: the restart test did not run (no 'running' marker)"; exit 1; }
grep -q "REAL-CLAMD-RESTART: after the option was back on" "$TRX_DIR/run.txt" || { echo "RED: the test did not reach its last step"; exit 1; }
grep -q "REAL-CLAMD-DOWN: running" "$TRX_DIR/run.txt" || { echo "RED: the long-outage test did not run (no 'REAL-CLAMD-DOWN: running' marker)"; exit 1; }
grep -q "REAL-CLAMD-DOWN: after clamd came back the document is: clean" "$TRX_DIR/run.txt" || { echo "RED: the long-outage test did not reach its last step"; exit 1; }
exit "$status"
