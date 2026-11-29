#!/usr/bin/env bash
# W3.3b's remaining heavy runs, under the supervisor's one-heavy-run-at-a-time rule (28 Nov):
#   1. take /private/tmp/portico-heavy.lock (mkdir; if it exists someone else holds it: wait and retry every minute);
#   2. write the owner line into it;
#   3. start only when the 5-minute load average is under 40;
#   4. release it when the runs end, on failure too (the EXIT trap): remove the owner file, then rmdir. A lock is never broken here.
# Runs, in order: the served expired-reads-ready mutant, the whole dotnet suite, the harness project. Each writes its own HEAD-stamped log
# through the committed scripts beside this one. Exit: 0 only if all three did what they must.
#   artifacts/w3/w3.3b/heavy-queue.sh [AFTER]
# AFTER (e.g. W4): the supervisor's queue order. Do not try for the lock until an owner line starting "AFTER " has been seen in it, so a
# free lock between two holders is left to the stream ahead of W3.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
LOCK=/private/tmp/portico-heavy.lock
after="${1:-}"
if [ -n "$after" ]; then
  until grep -q "^$after " "$LOCK/owner" 2>/dev/null; do
    echo "$(date '+%H:%M:%S') waiting for $after to take the lock (now: $(cat "$LOCK/owner" 2>/dev/null || echo '<free>')); checking every minute"
    sleep 60
  done
  echo "$(date '+%H:%M:%S') $after holds the lock; W3 is next"
fi
until mkdir "$LOCK" 2>/dev/null; do
  echo "$(date '+%H:%M:%S') lock held by: $(cat "$LOCK/owner" 2>/dev/null || echo '<no owner file>'); retrying in 1 min"
  sleep 60
done
release() { rm "$LOCK/owner" 2>/dev/null; rmdir "$LOCK" 2>/dev/null; echo "$(date '+%H:%M:%S') lock released"; }
trap release EXIT
echo "W3 $(date) (W3.3b heavy-queue.sh pid $$: served mutant, whole dotnet suite, harness)" > "$LOCK/owner"
echo "$(date '+%H:%M:%S') lock taken"
load5() { sysctl -n vm.loadavg | awk '{print int($3)}'; }   # "{ 1min 5min 15min }": field 3 is the 5-minute average
until [ "$(load5)" -lt 40 ]; do echo "$(date '+%H:%M:%S') 5-min load $(load5); waiting"; sleep 60; done
echo "$(date '+%H:%M:%S') start at load $(sysctl -n vm.loadavg)"
rc=0
artifacts/w3/w3.3b/run-mutant.sh expired-reads-ready served 7494 "an export past its hour reads Expired for every role" | tail -3 || rc=1
artifacts/w3/w3.3b/run-dotnet.sh full-dotnet | tail -4 || rc=1
artifacts/w3/w3.3b/run-harness.sh harness | tail -2 || rc=1
echo "$(date '+%H:%M:%S') done rc=$rc at load $(sysctl -n vm.loadavg)"
exit "$rc"
