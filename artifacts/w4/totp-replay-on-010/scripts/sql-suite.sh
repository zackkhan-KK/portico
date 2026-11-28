#!/usr/bin/env bash
# One db/tests SQL suite, on a Postgres this run creates and removes itself.
#
#   artifacts/w4/totp-replay-on-010/scripts/sql-suite.sh <log file> <suite file> <expected passes>
#
# docker run --rm postgres:16 on a loopback port Docker picks (never 5432, never another project's server). Every
# migration in db/migrations is applied in lexical order (990 last), then the suite runs in that same fresh database.
# The run is green only if psql exits 0 AND the suite printed exactly <expected passes> 'pass' notices; the log says which.
# Exits 0 green, 1 red. The log's first line is the head SHA. Logs are written only by this script; never edit one by hand.
set -uo pipefail
LOG="${1:?log file}"; SUITE="${2:?suite file}"; EXPECTED="${3:?expected passes}"
cd "$(git rev-parse --show-toplevel)" || exit 2
mkdir -p "$(dirname "$LOG")"
NAME="portico-sqlsuite-$$"
export PGPASSWORD="sqlsuite-$$-pw" PGUSER=postgres PGHOST=127.0.0.1
docker run --rm -d --name "$NAME" -p 127.0.0.1::5432 -e POSTGRES_PASSWORD="$PGPASSWORD" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" >/dev/null 2>&1' EXIT
PGPORT=$(docker port "$NAME" 5432/tcp | head -1 | awk -F: '{print $NF}'); export PGPORT
[ "$PGPORT" != "5432" ] || { echo "refusing: Docker gave this container port 5432" >&2; exit 4; }
for i in $(seq 1 60); do psql -X -q -d postgres -c 'select 1' >/dev/null 2>&1 && break; sleep 1; done
status=1
{
  git rev-parse HEAD
  echo "uncommitted non-artifact changes: $(git status --porcelain | grep -v artifacts/ | wc -l | tr -d ' ')"
  echo "throwaway Postgres: container $NAME (docker run --rm, postgres:16) on 127.0.0.1:$PGPORT"
  echo "suite: $SUITE, expected passes: $EXPECTED"
  applied=0
  for f in db/migrations/*.sql; do
    if ! PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d postgres -f "$f" > /dev/null 2> "${TMPDIR:-/tmp}/sqlsuite-$$.err"; then
      echo "MIGRATION FAILED: $f"; cat "${TMPDIR:-/tmp}/sqlsuite-$$.err"; applied=-1; break
    fi
    applied=$((applied + 1))
  done
  if [ "$applied" -ge 0 ]; then
    echo "migrations applied: $applied"
    out=$(psql -X -v ON_ERROR_STOP=1 -d postgres -f "$SUITE" 2>&1); code=$?
    echo "$out"
    passes=$(grep -c 'NOTICE:  pass  ' <<< "$out")
    echo "psql exit: $code, passes: $passes (expected $EXPECTED)"
    if [ "$code" -eq 0 ] && [ "$passes" -eq "$EXPECTED" ]; then echo "RESULT: GREEN"; status=0; else echo "RESULT: RED"; fi
  else
    echo "RESULT: RED (migrations)"
  fi
} > "$LOG" 2>&1
tail -3 "$LOG"
exit "$status"
