#!/usr/bin/env bash
# serve-guard.3, red then green, against a throwaway Postgres this script starts (docker run --rm, named portico-w6guard3-<pid>, published on 127.0.0.1 ONLY, random password) and removes at the end.
# No other container is touched.
#   artifacts/w6/serve-guard/scripts/guard-proof-3.sh <prev:<ref> | new> <out file>
#   prev:<ref> = the tree of <ref> (main before serve-guard.3): the RED record
#   new        = this checkout's HEAD (committed): the GREEN record
# Every script runs from `git archive <tree>` extracted under a temp directory (a throwaway git repository), so what ran is exactly what that commit holds. The first line of the record is
# `git rev-parse HEAD`; the record is normalised as it is written (paths, port, process ids), never afterwards.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
mode="${1:?prev:<ref> | new}"; OUT="${2:?out file}"
case "$mode" in prev:*) TREE_REF="$(git rev-parse "${mode#prev:}")" ;; new) TREE_REF="$(git rev-parse HEAD)"; [[ -z "$(git status --porcelain -- bin setup.sh db/tests)" ]] || { echo "commit first: the tree under test is HEAD" >&2; exit 2; } ;; *) echo "bad mode" >&2; exit 64 ;; esac
T="$(mktemp -d "${TMPDIR:-/tmp}/guard-proof3.XXXXXX")"; TREE="$T/tree"; mkdir -p "$TREE"
git archive "$TREE_REF" | tar -x -C "$TREE"
( cd "$TREE" && git init -q && git add -A && git -c user.name=proof -c user.email=proof@localhost commit -qm "tree of $TREE_REF" )
NAME="portico-w6guard3-$$"; PW="$(openssl rand -hex 16)"
PORT="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
docker run -d --rm --name "$NAME" -p "127.0.0.1:$PORT:5432" -e POSTGRES_PASSWORD="$PW" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" > /dev/null 2>&1' EXIT
for _ in $(seq 1 60); do docker exec "$NAME" pg_isready -q -U postgres 2>/dev/null && break; sleep 1; done
sleep 2
dx() { docker exec -e PGPASSWORD="$PW" "$NAME" "$@"; }
q() { dx psql -X -At -U postgres -d postgres -c "$1"; }
qd() { dx psql -X -At -U postgres -d "$1" -c "$2"; }
kill_tree() { local p=$1 c; for c in $(pgrep -P "$p" 2>/dev/null); do kill_tree "$c"; done; kill "$p" 2>/dev/null; return 0; }   # only the PIDs this script started
norm() { sed -E "s#$(printf '%s' "$T" | sed 's/[.[\*^$]/\\&/g')#<tmp>#g; s#$(printf '%s' "$PWD" | sed 's/[.[\*^$]/\\&/g')#<repo>#g; s#/(private/)?var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g; s#:$PORT#:<port>#g; s#portico_status_t?[0-9]+#portico_status_<pid>#g; s#mg_[0-9]+_[0-9]+#mg_<epoch>_<pid>#g"; }
state() { echo "   server state: databases=[$(q "select coalesce(string_agg(datname, ',' order by datname), '') from pg_database where datname not in ('postgres','template0','template1')")] marker=[$(q "select coalesce(shobj_description(oid,'pg_database'),'') from pg_database where datname='postgres'")]"; }
reset_dbs() { local d; for d in $(q "select datname from pg_database where datname not in ('postgres','template0','template1')"); do dx dropdb -U postgres --force "$d" 2>/dev/null; done; }
envs() { env PGUSER=postgres PGPASSWORD="$PW" PGPORT="$PORT" PGHOST=127.0.0.1 "$@"; }
mark() {   # the helper of this tree, through loopback
  local out rc; out="$(cd "$TREE" && envs bin/mark-throwaway-cluster.sh 2>&1)"; rc=$?; echo "$out" | cut -c1-230; echo "   mark exit=$rc"
}
# run <log name> <seconds> <command...>: run a script of the tree in the background, wait for it to exit (at most <seconds>), print its exit code and the lines that matter; kill it (only it) if it is still going.
run() {
  local log="$T/$1.log" max="$2"; shift 2
  ( cd "$TREE" && envs "$@" > "$log" 2>&1 ) &
  RPID=$!; local i
  for ((i = 0; i < max; i++)); do kill -0 "$RPID" 2>/dev/null || break; sleep 1; done
  if kill -0 "$RPID" 2>/dev/null; then kill_tree "$RPID"; wait "$RPID" 2>/dev/null; RC="still running after ${max}s (stopped by this proof)"; else wait "$RPID" 2>/dev/null; RC="exit $?"; fi
  RLOG="$log"
}
said() {   # the line that says what the script did; when it ran to the end without refusing anything, that is said, with its last line, so an empty result is never read as a refusal
  local l; l="$(grep -m1 -E 'Refusing|SKIPPED|not fresh|marked |ROLLBACK CHECK|All [0-9]+ suites|TESTS FAILED|ERROR' "$RLOG" | cut -c1-260)"
  [[ -n "$l" ]] || l="(no refusal) last line: $(grep -v '^[[:space:]]*$' "$RLOG" | tail -1 | cut -c1-200)"
  echo "$l"
}

{
  git rev-parse HEAD
  echo "tree under test: $mode = $TREE_REF; guard sha256 $([[ -f $TREE/bin/throwaway-guard.sh ]] && shasum -a 256 "$TREE/bin/throwaway-guard.sh" | cut -d' ' -f1 || echo absent)"
  echo "server: docker run --rm postgres:16, published on 127.0.0.1:$PORT only, random password"
  state

  echo; echo "### item 4. status.sh on an UNMARKED cluster: the SKIPPED line must say WHY"
  run n1 60 bin/status.sh --brief; echo "   RESULT: $RC"; grep -m1 'database checks' "$RLOG" | cut -c1-300
  mark; state

  echo; echo "### CONTROL. setup.sh on the marked, fresh cluster still runs to the end"
  run s0 600 env DB=portico_guard ./setup.sh; echo "   RESULT: $RC; $(grep -m1 -E 'All [0-9]+ suites|TESTS FAILED|Refusing' "$RLOG")"
  echo "   portico_guard comment: [$(q "select coalesce(shobj_description(oid,'pg_database'),'') from pg_database where datname='portico_guard'")]"
  reset_dbs

  echo; echo "### item 1. a database named like a rig one (portico_guard) that somebody else made, holding data, on the marked cluster: setup.sh must NOT drop it"
  dx createdb -U postgres portico_guard; qd portico_guard "create table important(id int); insert into important values (1), (2), (3)" > /dev/null
  echo "   before: important has $(qd portico_guard 'select count(*) from important') rows; comment [$(q "select coalesce(shobj_description(oid,'pg_database'),'') from pg_database where datname='portico_guard'")]"
  run s1 90 env DB=portico_guard ./setup.sh; echo "   RESULT: $RC; $(said)"
  after="$(qd portico_guard 'select count(*) from important' 2>&1 | head -1)"
  echo "   after: $( [[ "$after" =~ ^[0-9]+$ ]] && echo "important still has $after rows: NOT dropped" || echo "the database was DROPPED and rebuilt ($after)")"
  reset_dbs

  echo; echo "### item 2. rollback_008_check.sh and rollback_009_check.sh against a database the rig did not make (no comment): they must refuse before touching it"
  for n in 008 009; do
    dx createdb -U postgres portico_t_rb$n
    run rb$n 120 db/tests/rollback_${n}_check.sh portico_t_rb$n; echo "-- rollback_${n}_check.sh on an uncommented database: $RC; $(said)"
    echo "   tables in it afterwards: $(qd portico_t_rb$n "select count(*) from information_schema.tables where table_schema = 'public'")"
  done
  echo "-- control: the same check on a database that carries the rig's comment proceeds"
  q "comment on database portico_t_rb008 is 'portico:rig-database'" > /dev/null
  run rbc 180 db/tests/rollback_008_check.sh portico_t_rb008; echo "   $RC; $(said)"
  reset_dbs

  echo; echo "### item 3. a database this rig did not make appears while setup.sh is RUNNING: the next drop must re-check and refuse"
  ( cd "$TREE" && envs env DB=portico_guard ./setup.sh > "$T/s4.log" 2>&1 ) & SPID=$!
  for _ in $(seq 1 120); do [[ "$(q "select count(*) from pg_database where datname = 'portico_guard'")" == 1 ]] && break; sleep 1; done
  dx createdb -U postgres customer_records; echo "   customer_records created while setup.sh runs (portico_guard existed: yes)"
  for _ in $(seq 1 180); do kill -0 "$SPID" 2>/dev/null || break; sleep 1; done
  if kill -0 "$SPID" 2>/dev/null; then kill_tree "$SPID"; wait "$SPID" 2>/dev/null; echo "   RESULT: still running 180 s later (stopped by this proof): it did not notice"; else wait "$SPID" 2>/dev/null; echo "   RESULT: exit $?"; fi
  grep -m1 -E 'Refusing|All [0-9]+ suites|TESTS FAILED' "$T/s4.log" | cut -c1-260
  echo "   suite databases left: $(q "select coalesce(string_agg(datname, ',' order by datname), '') from pg_database where datname like 'portico\_guard\_t\_%'")"
  reset_dbs

  echo; echo "### item 1 (names). databases that the OLD pattern let through by name but that no rig ever makes: guard_customer_data and mg_1_2_x"
  for d in guard_customer_data mg_1_2_x; do
    dx createdb -U postgres "$d"
    run nm 60 bin/status.sh --brief; echo "-- with $d on the cluster, status.sh: $RC"; grep -m1 -E 'database checks|connection  ' "$RLOG" | cut -c1-300
    reset_dbs
  done

  echo; echo "### item 5. what a used server has beyond schemas, functions, extensions and roles: the helper must refuse to mark it"
  # the runs above made the portico_* roles (the migrations create roles, which outlive their databases): a real throwaway has none, so they are removed to put the cluster back to a FRESH state
  for r in $(q "select rolname from pg_roles where oid <> 10 and rolname !~ '^pg_'"); do dx psql -X -q -U postgres -d postgres -c "drop role \"$r\"" > /dev/null 2>&1; done
  echo "roles left after the reset: [$(q "select coalesce(string_agg(rolname, ','), '') from pg_roles where oid <> 10 and rolname !~ '^pg_'")]"
  fresh_case() {   # name, database, SQL that adds the trait, SQL that removes it
    q "comment on database postgres is ''" > /dev/null; qd "$2" "$3" > /dev/null
    echo; echo "### freshness case $1"; mark; state; qd "$2" "$4" > /dev/null
  }
  fresh_case G1-user-type        postgres  "create type mood as enum ('sad', 'ok')"                                                      "drop type mood"
  fresh_case G2-event-trigger    postgres  "create function public.et() returns event_trigger language plpgsql as 'begin end'; create event trigger et on ddl_command_start execute function public.et()" "drop event trigger et; drop function public.et()"
  fresh_case G3-template1-table  template1 "create table junk(id int)"                                                                    "drop table junk"
  q "comment on database postgres is ''" > /dev/null; echo; echo "### a fresh cluster is still markable"; mark
} 2>&1 | norm | tee "$OUT"
