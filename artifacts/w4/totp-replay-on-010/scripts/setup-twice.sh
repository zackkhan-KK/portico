#!/usr/bin/env bash
# setup.sh, twice in a row, on a Postgres this run creates and removes itself.
#
#   artifacts/w4/totp-replay-on-010/scripts/setup-twice.sh <out dir>
#
# docker run --rm postgres:16 on a loopback port Docker picks (never 5432, never another project's server). The cluster is
# fresh, so bin/mark-throwaway-cluster.sh (the sanctioned way) marks it, and setup.sh's own guards then accept it. The exit
# trap stops the container. The second run proves setup.sh is repeatable from the state the first one left.
# Each log's first line is the head SHA. Logs are written only by this script; never edit one by hand.
set -uo pipefail
OUT="${1:?out dir}"
cd "$(git rev-parse --show-toplevel)" || exit 2
mkdir -p "$OUT"
HEAD_SHA=$(git rev-parse HEAD)
NAME="portico-totp-setup-$$"
export PGPASSWORD="totp-$$-pw" PGUSER=postgres PGHOST=127.0.0.1
docker run --rm -d --name "$NAME" -p 127.0.0.1::5432 -e POSTGRES_PASSWORD="$PGPASSWORD" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" >/dev/null 2>&1' EXIT
PGPORT=$(docker port "$NAME" 5432/tcp | head -1 | awk -F: '{print $NF}'); export PGPORT
[ "$PGPORT" != "5432" ] || { echo "refusing: Docker gave this container port 5432" >&2; exit 4; }
for i in $(seq 1 60); do psql -X -q -d postgres -c 'select 1' >/dev/null 2>&1 && break; sleep 1; done
{
  echo "$HEAD_SHA"
  echo "throwaway Postgres: container $NAME (docker run --rm, postgres:16) on 127.0.0.1:$PGPORT"
  bin/mark-throwaway-cluster.sh 2>&1
} > "$OUT/mark.log"
status=0
for n in 1 2; do
  {
    echo "$HEAD_SHA"
    echo "run $n of 2: ./setup.sh against $PGHOST:$PGPORT"
    ./setup.sh 2>&1
    echo "exit: $?"
  } > "$OUT/setup-run$n.log"
  tail -4 "$OUT/setup-run$n.log"
  grep -q '^exit: 0$' "$OUT/setup-run$n.log" || status=1
done
exit "$status"
