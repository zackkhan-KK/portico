#!/usr/bin/env bash
# The serve-app.sh guard, red then green, against a throwaway Postgres this script starts (docker run --rm, named portico-w6guard-<pid>, published on 0.0.0.0 so that the machine's
# LAN address reaches it: that is the "non-loopback PGHOST" case) and removes at the end. No other container is touched.
#   artifacts/w6/serve-guard/scripts/guard-proof.sh <old|new> <out file>
#   old  = bin/serve-app.sh as main has it (git show main:...): the RED record, every case proceeds to `create database` and `alter role`
#   new  = bin/serve-app.sh of this checkout: cases A-E exit 2 before any SQL that changes anything, F (marked, loopback) serves
# The first line of the record is `git rev-parse HEAD`.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
which="${1:?old|new}"; OUT="${2:?out file}"
T="$(mktemp -d "${TMPDIR:-/tmp}/guard-proof.XXXXXX")"
if [[ "$which" == old ]]; then git show "$(git merge-base main HEAD):bin/serve-app.sh" > "$T/serve-app.sh"; else cp bin/serve-app.sh "$T/serve-app.sh"; cp bin/throwaway-guard.sh "$T/"; fi
chmod +x "$T/serve-app.sh"
NAME="portico-w6guard-$$"; PW="guard-$$-pw"
LAN="$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || hostname -I 2>/dev/null | awk '{print $1}')"
docker run -d --rm --name "$NAME" -p 0.0.0.0::5432 -e POSTGRES_PASSWORD="$PW" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" > /dev/null 2>&1' EXIT
PORT="$(docker port "$NAME" 5432/tcp | head -1 | awk -F: '{print $NF}')"
for _ in $(seq 1 60); do docker exec "$NAME" pg_isready -q -U postgres 2>/dev/null && break; sleep 1; done
sleep 2
kill_tree() { local p=$1 c; for c in $(pgrep -P "$p" 2>/dev/null); do kill_tree "$c"; done; kill "$p" 2>/dev/null; return 0; }   # only the PIDs this script started
q() { docker exec -e PGPASSWORD="$PW" "$NAME" psql -X -At -U postgres -d postgres -c "$1"; }
state() { echo "   server state: databases=[$(q "select string_agg(datname, ',' order by datname) from pg_database where datname like 'guard\_%' or datname like 'portico\_%'")] portico roles=[$(q "select coalesce(string_agg(rolname, ',' order by rolname), '') from pg_roles where rolname like 'portico\_%'")]"; }
# one case: name, then the environment as `VAR=value` words; runs the script from the checkout and stops it as soon as it has either refused or got as far as printing "database ..." (it then serves forever)
run_case() {
  local name="$1"; shift
  local log="$T/$name.log" db="guard_$(echo "$name" | tr 'A-Z-' 'a-z_')_$$"
  echo; echo "### case $name: $*"
  ( cd "$PWD" && env PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" APPDB="$db" "$@" "$T/serve-app.sh" "$PWD" 7491 "$T/work-$name" > "$log" 2>&1 ) &
  local pid=$! i
  for i in $(seq 1 90); do
    kill -0 "$pid" 2>/dev/null || break
    grep -q "^database " "$log" && break
    sleep 1
  done
  if kill -0 "$pid" 2>/dev/null; then
    # it got as far as serving: stop it (the process group of this subshell child and its dotnet)
    kill_tree "$pid"; wait "$pid" 2>/dev/null
    echo "   RESULT: PROCEEDED (it created $db and altered the roles; first lines: $(head -c 160 "$log" | head -1))"
  else
    wait "$pid" 2>/dev/null; local rc=$?
    echo "   RESULT: exit $rc; $(grep -m1 -E 'Refusing|ERROR' "$log" | cut -c1-200)"
  fi
  state
}
{
  git rev-parse HEAD
  echo "script under test: $which ($([[ $which == old ]] && echo "main's bin/serve-app.sh, no guard" || echo "this checkout's bin/serve-app.sh + bin/throwaway-guard.sh")); sha256 $(shasum -a 256 "$T/serve-app.sh" | cut -d' ' -f1)"
  echo "server: docker run --rm postgres:16 on port $PORT, reachable on 127.0.0.1 and on this machine's address ${LAN:-?}; initial $(q "select 'databases=' || count(*) from pg_database")"
  state
  run_case A-non-loopback-host        PGHOST="$LAN"
  run_case B-unmarked-loopback        PGHOST=127.0.0.1
  run_case C-hostaddr-elsewhere       PGHOST=127.0.0.1 PGHOSTADDR="$LAN"
  run_case D-pgservice                PGHOST=127.0.0.1 PGSERVICE=anything
  run_case E-host-list                PGHOST="127.0.0.1,$LAN"
  echo; echo "### mark the cluster (bin/mark-throwaway-cluster.sh, loopback)"
  if [[ "$which" == new ]]; then
    PGHOST="$LAN" PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" bin/mark-throwaway-cluster.sh 2>&1 | head -2
    echo "(marking through the non-loopback address must refuse, so the marker is set through loopback)"
    PGHOST=127.0.0.1 PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" bin/mark-throwaway-cluster.sh 2>&1 | head -2
  else
    q "comment on database postgres is 'portico:e2e-throwaway-cluster'"; echo "marked (psql directly: the old tree has no helper)"
  fi
  run_case F-marked-loopback          PGHOST=127.0.0.1
  run_case G-marked-but-non-loopback  PGHOST="$LAN"
} 2>&1 | tee "$OUT"
