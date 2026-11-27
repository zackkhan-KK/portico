#!/usr/bin/env bash
# The throwaway guard, red then green, against a throwaway Postgres this script starts (docker run --rm, named portico-w6guard-<pid>) and removes at the end. It is published on 127.0.0.1 and on
# this machine's LAN address ONLY (never 0.0.0.0), on the same random port, with a random password; the LAN address is the "non-loopback PGHOST". No other container is touched.
#   artifacts/w6/serve-guard/scripts/guard-proof.sh <old | prev:<ref> | new> <out file>
#   old        = the tree before any guard (the merge base with main): the RED record, everything proceeds
#   prev:<ref> = the tree of <ref> (the first guard, before round 1): the RED record for the cases round 1 added (host list with a socket arm, a non-fresh cluster, ...)
#   new        = this checkout's HEAD (committed): the GREEN record
# Every script runs from `git archive <tree>` extracted under a temp directory, so what ran is exactly what that commit holds. The first line of the record is `git rev-parse HEAD`.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
mode="${1:?old | prev:<ref> | new}"; OUT="${2:?out file}"
case "$mode" in old) TREE_REF="$(git merge-base main HEAD)" ;; prev:*) TREE_REF="$(git rev-parse "${mode#prev:}")" ;; new) TREE_REF="$(git rev-parse HEAD)"; [[ -z "$(git status --porcelain -- bin setup.sh db/tests)" ]] || { echo "commit first: the tree under test is HEAD" >&2; exit 2; } ;; *) echo "bad mode" >&2; exit 64 ;; esac
T="$(mktemp -d "${TMPDIR:-/tmp}/guard-proof.XXXXXX")"; TREE="$T/tree"; mkdir -p "$TREE"
git archive "$TREE_REF" | tar -x -C "$TREE"
# setup.sh's registration check enumerates files with `git ls-files`, so the extracted tree is a real (throwaway) git repository
( cd "$TREE" && git init -q && git add -A && git -c user.name=proof -c user.email=proof@localhost commit -qm "tree of $TREE_REF" )
NAME="portico-w6guard-$$"; PW="$(openssl rand -hex 16)"
LAN="$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || hostname -I 2>/dev/null | awk '{print $1}')"
[[ -n "$LAN" ]] || { echo "no LAN address found" >&2; exit 3; }
PORT="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
docker run -d --rm --name "$NAME" -p "127.0.0.1:$PORT:5432" -p "$LAN:$PORT:5432" -e POSTGRES_PASSWORD="$PW" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" > /dev/null 2>&1' EXIT
for _ in $(seq 1 60); do docker exec "$NAME" pg_isready -q -U postgres 2>/dev/null && break; sleep 1; done
sleep 2
q() { docker exec -e PGPASSWORD="$PW" "$NAME" psql -X -At -U postgres -d postgres -c "$1"; }
kill_tree() { local p=$1 c; for c in $(pgrep -P "$p" 2>/dev/null); do kill_tree "$c"; done; kill "$p" 2>/dev/null; return 0; }   # only the PIDs this script started
state() { echo "   server state: databases=[$(q "select coalesce(string_agg(datname, ',' order by datname), '') from pg_database where datname not in ('postgres','template0','template1')")] portico roles=[$(q "select coalesce(string_agg(rolname, ',' order by rolname), '') from pg_roles where rolname like 'portico\_%'")] marker=[$(q "select coalesce(shobj_description(oid,'pg_database'),'') from pg_database where datname='postgres'")]"; }
# The committed record is NORMALISED as it is written (never by hand afterwards): this machine's LAN address becomes $LAN, local paths <repo> / <tmp>, the published port, process ids and the gate's
# epoch/pid in database names become placeholders. ci-local.sh --log does the same for its paths.
LANRE="$(printf '%s' "$LAN" | sed 's/\./\\./g')"
norm() { sed -E "s#$LANRE#\$LAN#g; s#$(printf '%s' "$T" | sed 's/[.[\*^$]/\\&/g')#<tmp>#g; s#$(printf '%s' "$PWD" | sed 's/[.[\*^$]/\\&/g')#<repo>#g; s#/(private/)?var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g; s#:$PORT#:<port>#g; s#(guard_[a-z0-9_]*)_$$#\\1_<pid>#g; s#mg_[0-9]+_[0-9]+#mg_<epoch>_<pid>#g; s#portico_status_[0-9]+#portico_status_<pid>#g; s#_$$([^0-9])#_<pid>\\1#g"; }
drop_all() { for d in $(q "select datname from pg_database where datname not in ('postgres','template0','template1')"); do docker exec -e PGPASSWORD="$PW" "$NAME" dropdb -U postgres --force "$d" 2>/dev/null; done; }
# run a script from the tree with an environment; stop it once it has either exited or created a database (it then serves or runs for minutes). $1 name, $2 what to wait for, then env words, then `--`, then the command.
run_case() {
  local name="$1" waitfor="$2"; shift 2
  local envw=(); while [[ "$1" != -- ]]; do envw+=("$1"); shift; done; shift
  local log="$T/$(echo "$name" | tr 'A-Z-' 'a-z_').log" db="guard_$(echo "$name" | tr 'A-Z-' 'a-z_')_$$"
  echo; echo "### case $name: ${envw[*]-} -- $*"
  ( cd "$TREE" && env PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" APPDB="$db" ${envw[@]+"${envw[@]}"} "$@" > "$log" 2>&1 ) &
  local pid=$! i
  for i in $(seq 1 120); do
    kill -0 "$pid" 2>/dev/null || break
    [[ "$(q "select count(*) from pg_database where datname not in ('postgres','template0','template1') and datname ~ '$waitfor'")" -gt 0 ]] && break
    sleep 1
  done
  if kill -0 "$pid" 2>/dev/null; then
    kill_tree "$pid"; wait "$pid" 2>/dev/null
    echo "   RESULT: PROCEEDED (it got as far as creating a database)$(grep -m1 -E '^WARNING' "$log" | cut -c1-200 | sed 's/^/; /')"
  else
    wait "$pid" 2>/dev/null; local rc=$?
    local said; said="$(grep -m1 -E 'Refusing|ERROR|SKIPPED|not fresh|already marked|marked |^connection +ok|apply from zero' "$log" | cut -c1-210)"
    # a script that ran to the end without refusing says so, with the first thing it printed, so an empty result is never mistaken for a refusal
    [[ -n "$said" || "$rc" -ne 0 ]] || said="(no refusal) $(grep -m1 -v '^[[:space:]]*$' "$log" | cut -c1-180)"
    echo "   RESULT: exit $rc; $said"
  fi
  state
  sleep 1; drop_all
}
mark_loopback() {  # the helper of this tree, through loopback
  if [[ -x "$TREE/bin/mark-throwaway-cluster.sh" ]]; then
    local out rc; out="$(cd "$TREE" && PGHOST=127.0.0.1 PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" bin/mark-throwaway-cluster.sh 2>&1)"; rc=$?
    echo "$out" | cut -c1-210; echo "   mark exit=$rc"
  else q "comment on database postgres is 'portico:e2e-throwaway-cluster'" > /dev/null; echo "   (this tree has no helper: marked by psql)"; fi
}
{
  git rev-parse HEAD
  echo "tree under test: $mode = $TREE_REF; serve-app.sh sha256 $(shasum -a 256 "$TREE/bin/serve-app.sh" | cut -d' ' -f1); guard $([[ -f $TREE/bin/throwaway-guard.sh ]] && shasum -a 256 "$TREE/bin/throwaway-guard.sh" | cut -d' ' -f1 || echo 'absent')"
  echo "server: docker run --rm postgres:16, published on 127.0.0.1:$PORT and $LAN:$PORT only, random password; initial databases=$(q "select count(*) from pg_database")"
  state
  S="bin/serve-app.sh"; W="$T/work"
  run_case A-non-loopback-host      '^guard_'  PGHOST="$LAN"                              -- "$S" "$TREE" 7491 "$W-a"
  run_case B-unmarked-loopback      '^guard_'  PGHOST=127.0.0.1                           -- "$S" "$TREE" 7491 "$W-b"
  run_case C-hostaddr-elsewhere     '^guard_'  PGHOST=127.0.0.1 PGHOSTADDR="$LAN"         -- "$S" "$TREE" 7491 "$W-c"
  run_case D-pgservice              '^guard_'  PGHOST=127.0.0.1 PGSERVICE=anything        -- "$S" "$TREE" 7491 "$W-d"
  run_case E-host-list              '^guard_'  PGHOST="127.0.0.1,$LAN"                    -- "$S" "$TREE" 7491 "$W-e"
  run_case H-socket-arm-host-list   '^guard_'  PGHOST="/nonexistent,$LAN"                 -- "$S" "$TREE" 7491 "$W-h"
  run_case I-pghost-unset           '^guard_'  PGHOST=                                    -- "$S" "$TREE" 7491 "$W-i"
  run_case K-bad-database-name      '.'        PGHOST=127.0.0.1 APPDB='x;y'               -- "$S" "$TREE" 7491 "$W-k"
  echo; echo "### the other scripts that create and drop databases, on the UNMARKED cluster"
  run_case L-setup-sh               '^portico'  PGHOST=127.0.0.1 DB=portico_guard          -- ./setup.sh
  run_case M-mutation-gate          '^mg_'      PGHOST=127.0.0.1                           -- db/tests/mutation_gate.sh --require-full --out-root "$T/mg"
  run_case N-status-sh              '^portico_status' PGHOST=127.0.0.1                     -- bin/status.sh --brief
  echo; echo "### J: a cluster that is NOT fresh (a database with data in it) must not be markable"
  docker exec -e PGPASSWORD="$PW" "$NAME" createdb -U postgres customer_records; q "select 1" > /dev/null
  mark_loopback; state
  docker exec -e PGPASSWORD="$PW" "$NAME" dropdb -U postgres --force customer_records
  echo; echo "### mark the now-fresh cluster through loopback (and again: it is idempotent)"
  mark_loopback; mark_loopback; state
  echo "(marking through the LAN address must refuse)"
  ( cd "$TREE" && PGHOST="$LAN" PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" bin/mark-throwaway-cluster.sh 2>&1 | cut -c1-200; true ) 2>&1 | head -2
  run_case F-marked-loopback        '^guard_'   PGHOST=127.0.0.1                           -- "$S" "$TREE" 7491 "$W-f"
  run_case G-marked-non-loopback    '^guard_'   PGHOST="$LAN"                              -- "$S" "$TREE" 7491 "$W-g"
  run_case H2-marked-socket-arm     '^guard_'   PGHOST="/nonexistent,$LAN"                 -- "$S" "$TREE" 7491 "$W-h2"
  run_case K2-marked-bad-db-name    '.'         PGHOST=127.0.0.1 APPDB='x;y'               -- "$S" "$TREE" 7491 "$W-k2"
  run_case L2-setup-sh-marked       '^portico'  PGHOST=127.0.0.1 DB=portico_guard          -- ./setup.sh
  run_case M2-mutation-gate-marked  '^mg_'      PGHOST=127.0.0.1                           -- db/tests/mutation_gate.sh --require-full --out-root "$T/mg2"
  # ---- serve-guard.2 cases. Everything above runs against the cluster as before; these run on the MARKED cluster.
  echo; echo "### the marker helper's freshness check: each case unmarks the cluster, adds ONE used-server trait, runs the helper (mark exit 2 + the reason is wanted), removes the trait"
  # the cases above made the portico_* roles (the migrations create roles, which outlive their databases): a real throwaway has none, so remove them to put the cluster back to a FRESH state
  for r in $(q "select rolname from pg_roles where oid <> 10 and rolname !~ '^pg_'"); do docker exec -e PGPASSWORD="$PW" "$NAME" psql -X -q -U postgres -d postgres -c "drop role \"$r\"" > /dev/null 2>&1; done
  echo "roles left after the reset: [$(q "select coalesce(string_agg(rolname, ','), '') from pg_roles where oid <> 10 and rolname !~ '^pg_'")]"
  fresh_case() {  # name, SQL that adds the trait, SQL that removes it
    q "comment on database postgres is ''" > /dev/null; q "$2" > /dev/null
    echo; echo "### freshness case $1"; mark_loopback; state; q "$3" > /dev/null
  }
  fresh_case F1-extra-schema     "create schema customer_data"                                                   "drop schema customer_data"
  fresh_case F2-user-function    "create function public.lookup() returns int language sql as 'select 1'"          "drop function public.lookup()"
  fresh_case F3-extension        "create extension pgcrypto"                                                      "drop extension pgcrypto"
  fresh_case F4-extra-role       "create role report_reader"                                                      "drop role report_reader"
  q "comment on database postgres is ''" > /dev/null; echo; echo "### a fresh cluster is still markable"; mark_loopback
  echo; echo "### a connection string in the database name (libpq takes the host from it, not from PGHOST), on the MARKED cluster"
  CS="host=$LAN dbname=postgres"
  run_case P1-pgdatabase-status     '^portico_status' PGHOST=127.0.0.1 PGDATABASE="$CS"                  -- bin/status.sh --brief
  run_case P2-pgdatabase-serve      '^guard_'    PGHOST=127.0.0.1 PGDATABASE="$CS"                       -- "$S" "$TREE" 7491 "$W-p2"
  run_case P3-pgdatabase-url        '^guard_'    PGHOST=127.0.0.1 PGDATABASE="postgresql://postgres@$LAN:$PORT/postgres" -- "$S" "$TREE" 7491 "$W-p3"
  run_case P4-gate-admin-db         '^mg_'       PGHOST=127.0.0.1 GATE_ADMIN_DB="$CS"                    -- db/tests/mutation_gate.sh --require-full --out-root "$T/mg3"
  echo; echo "### a MARKED cluster that holds a database this rig did not make (customer_records): the scripts that DROP refuse, serve-app.sh warns"
  withdb() { docker exec -e PGPASSWORD="$PW" "$NAME" createdb -U postgres customer_records; "$@"; }
  withdb run_case U1-setup-sh        '^portico'        PGHOST=127.0.0.1 DB=portico_guard                  -- ./setup.sh
  withdb run_case U2-mutation-gate   '^mg_'            PGHOST=127.0.0.1                                   -- db/tests/mutation_gate.sh --require-full --out-root "$T/mg4"
  withdb run_case U3-status-sh       '^portico_status' PGHOST=127.0.0.1                                   -- bin/status.sh --brief
  withdb run_case U4-serve-app-warns '^guard_'         PGHOST=127.0.0.1                                   -- "$S" "$TREE" 7491 "$W-u4"
  echo; echo "### the expected names do not trip it: a portico_*, mg_ and guard_ database beside setup.sh"
  docker exec -e PGPASSWORD="$PW" "$NAME" createdb -U postgres portico_e2e; docker exec -e PGPASSWORD="$PW" "$NAME" createdb -U postgres guard_old_run_1
  run_case U5-expected-names-ok      '^portico_guard'  PGHOST=127.0.0.1 DB=portico_guard                  -- ./setup.sh
} 2>&1 | norm | tee "$OUT"
