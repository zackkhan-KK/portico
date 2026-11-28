#!/usr/bin/env bash
# Runs ONE command from the repository root against a Postgres this run creates and removes itself, and logs it.
#
#   artifacts/w4/totp-replay-on-010/scripts/with-pg.sh <log file> <command> [args...]
#
# docker run --rm postgres:16 on a loopback port Docker picks (never 5432, never another project's server), marked as a throwaway
# with the sanctioned bin/mark-throwaway-cluster.sh (it refuses a cluster that is not fresh). The command gets PGHOST, PGPORT, PGUSER
# and PGPASSWORD in its environment. The exit trap stops the container. Exits with the command's exit code.
# The log's first line is the head SHA; it is written only by this script. Never edit one by hand.
set -uo pipefail
LOG="${1:?log file}"; shift
[ "$#" -ge 1 ] || { echo "usage: with-pg.sh <log file> <command> [args...]" >&2; exit 2; }
cd "$(git rev-parse --show-toplevel)" || exit 2
mkdir -p "$(dirname "$LOG")"
NAME="portico-withpg-$$"
export PGPASSWORD="withpg-$$-pw" PGUSER=postgres PGHOST=127.0.0.1
docker run --rm -d --name "$NAME" -p 127.0.0.1::5432 -e POSTGRES_PASSWORD="$PGPASSWORD" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" >/dev/null 2>&1' EXIT
PGPORT=$(docker port "$NAME" 5432/tcp | head -1 | awk -F: '{print $NF}'); export PGPORT
[ "$PGPORT" != "5432" ] || { echo "refusing: Docker gave this container port 5432" >&2; exit 4; }
for i in $(seq 1 60); do psql -X -q -d postgres -c 'select 1' >/dev/null 2>&1 && break; sleep 1; done
status=0
{
  git rev-parse HEAD
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
  echo "throwaway Postgres: container $NAME (docker run --rm, postgres:16) on 127.0.0.1:$PGPORT"
  bin/mark-throwaway-cluster.sh 2>&1
  echo "command: $*"
  "$@" 2>&1
  status=$?
  echo "exit: $status"
} > "$LOG" 2>&1
tail -4 "$LOG"
exit "$status"
