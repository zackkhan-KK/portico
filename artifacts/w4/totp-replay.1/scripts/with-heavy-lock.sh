#!/usr/bin/env bash
# Runs ONE heavy command (anything that starts Docker or Testcontainers) under the supervisor's one-heavy-run-at-a-time rule.
#
#   artifacts/w4/totp-replay.1/scripts/with-heavy-lock.sh <command> [args...]
#
# The rule: take the lock with `mkdir /private/tmp/portico-heavy.lock`; if that fails someone else holds it, so wait and retry; once held, write
# "W4 <date>" into <lock>/owner; start only when the 5-minute load average is under 40 (otherwise release and wait, so a loaded Mac is not made to wait
# on a lock this run holds idle); when the command ends, release: remove the owner file, then rmdir. Release on failure, interrupt and termination too.
# It never breaks a lock it did not take. Exits with the command's exit code.
set -uo pipefail
LOCK="${PORTICO_HEAVY_LOCK:-/private/tmp/portico-heavy.lock}"   # the override exists only so the wrapper itself can be tested on a throwaway path
WHO="W4"
MAXLOAD="${PORTICO_HEAVY_MAXLOAD:-40}"
HELD=""
release() { if [ -n "$HELD" ]; then rm -f "$LOCK/owner"; rmdir "$LOCK" 2>/dev/null; HELD=""; echo "[$(date '+%H:%M:%S')] lock released"; fi; }
trap release EXIT
trap 'exit 130' INT TERM
load5() { uptime | sed 's/.*load averages*: *//' | awk '{gsub(",", " "); print $2}'; }
waited=0
while true; do
  if mkdir "$LOCK" 2>/dev/null; then
    HELD=1
    l=$(load5)
    if awk -v l="$l" -v m="$MAXLOAD" 'BEGIN{exit !(l < m)}'; then
      echo "$WHO $(date)" > "$LOCK/owner"
      echo "[$(date '+%H:%M:%S')] lock taken after waiting ${waited}s (5-minute load $l)"
      break
    fi
    echo "[$(date '+%H:%M:%S')] lock free but the 5-minute load is $l (needs < $MAXLOAD): released, waiting"
    release
  else
    held_by=$(cat "$LOCK/owner" 2>/dev/null || echo "(no owner file)")
    [ $((waited % 600)) -eq 0 ] && echo "[$(date '+%H:%M:%S')] lock is held by: $held_by"
  fi
  sleep 60; waited=$((waited + 60))
done
"$@"
status=$?
echo "[$(date '+%H:%M:%S')] command exited $status"
exit "$status"
