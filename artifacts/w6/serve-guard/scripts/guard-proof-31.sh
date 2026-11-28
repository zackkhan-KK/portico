#!/usr/bin/env bash
# serve-guard.3.1, red then green, against a throwaway Postgres this script starts (docker run --rm, named portico-w6guard31-<pid>, published on 127.0.0.1 ONLY, random password) and removes at the
# end. No other container is touched. Nine items (docs/reviews/W6-serve-guard-round3.md), each with CHECK lines that say PASS or FAIL, and a count at the end.
#   artifacts/w6/serve-guard/scripts/guard-proof-31.sh <prev:<ref> | new> <out file>
#   prev:<ref> = the tree of <ref> (serve-guard.3, 897a9f91): the RED record
#   new        = this checkout's HEAD (committed): the GREEN record
# Every script runs from `git archive <tree>` extracted under a temp directory (a throwaway git repository), so what ran is exactly what that commit holds. The first line of the record is
# `git rev-parse HEAD`; the record is normalised as it is written (paths, port, process ids), never afterwards. Item 1 runs the tree's OWN workflow steps (ci-steps.sh). Items 2 and 3 put a psql
# shim in front of the guard (a call counter, a fault at call N, a hook that changes a database's comment just before the drop reaches the server): the shim only forwards to the real psql.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
mode="${1:?prev:<ref> | new}"; OUT="${2:?out file}"
case "$mode" in prev:*) TREE_REF="$(git rev-parse "${mode#prev:}")" ;; new) TREE_REF="$(git rev-parse HEAD)"; [[ -z "$(git status --porcelain -- bin setup.sh db/tests tests/README.md .github artifacts/mutation/proofs)" ]] || { echo "commit first: the tree under test is HEAD" >&2; exit 2; } ;; *) echo "bad mode" >&2; exit 64 ;; esac
T="$(mktemp -d "${TMPDIR:-/tmp}/guard-proof31.XXXXXX")"; TREE="$T/tree"; mkdir -p "$TREE"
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


SCRIPTS="$PWD/artifacts/w6/serve-guard/scripts"
REALPSQL="$(command -v psql)"
PASSN=0; FAILN=0
check() {   # check <item> <PASS|FAIL> <what>
  echo "   CHECK item $1: $3: $2"
  [[ "$2" == PASS ]] && PASSN=$((PASSN + 1)) || FAILN=$((FAILN + 1))
}
verdict() { [[ "$1" == "$2" ]] && echo PASS || echo FAIL; }   # verdict <got> <wanted>
exists_db() { q "select count(*) from pg_database where datname = '$1'"; }
comment_of() { q "select coalesce(shobj_description(oid,'pg_database'),'<none>') from pg_database where datname = '$1'"; }
fresh_reset() {   # the cluster as a throwaway starts: no databases, no portico roles, no marker
  reset_dbs
  for r in $(q "select rolname from pg_roles where oid <> 10 and rolname !~ '^pg_'"); do dx psql -X -q -U postgres -d postgres -c "drop role \"$r\"" > /dev/null 2>&1; done
  q "comment on database postgres is ''" > /dev/null
}

# ---- the psql shim: counts calls, logs the SQL, injects a fault at call N, and (HOOK_DB) changes a database's comment just before a `drop database` reaches the server. Everything else is forwarded.
SHIM="$T/shim"; mkdir -p "$SHIM"; printf '%s\n' "$REALPSQL" > "$SHIM/.real"
cat > "$SHIM/psql" <<'SHIMEOF'
#!/usr/bin/env bash
D="$(cd "$(dirname "$0")" && pwd)"; REAL="$(cat "$D/.real")"
n=$(( $(cat "$SHIM_COUNT" 2>/dev/null || echo 0) + 1 )); echo "$n" > "$SHIM_COUNT"
hascmd=0; text="$*"
for a in "$@"; do [[ "$a" == -c || "$a" == -f ]] && hascmd=1; done
stdin=""
if [[ $hascmd -eq 0 || " $* " == *" -f - "* ]]; then stdin="$(cat)"; text="$text $stdin"; fi
printf 'CALL %s: %s\n' "$n" "$(printf '%s' "$text" | tr '\n' ' ')" >> "$SHIM_LOG"
if [[ -n "${HOOK_DB:-}" && "$text" == *"drop database"* && ! -f "$SHIM_HOOKED" ]]; then
  : > "$SHIM_HOOKED"; "$REAL" -X -q -d postgres -c "comment on database \"$HOOK_DB\" is 'somebody-else'"
fi
if [[ "${FAULT_N:-0}" == "$n" ]]; then
  case "${FAULT_MODE:-fail}" in fail) echo "psql: error: injected failure at call $n" >&2; exit 2 ;; empty) exit 0 ;; garbage) echo "garbage"; exit 0 ;; esac
fi
if [[ -n "$stdin" || $hascmd -eq 0 ]]; then printf '%s\n' "$stdin" | "$REAL" "$@"; else exec "$REAL" "$@"; fi
SHIMEOF
chmod +x "$SHIM/psql"
shim_env() { env SHIM_COUNT="$T/shim.count" SHIM_LOG="$T/shim.log" SHIM_HOOKED="$T/shim.hooked" PATH="$SHIM:$PATH" "$@"; }
shim_reset() { : > "$T/shim.count"; : > "$T/shim.log"; rm -f "$T/shim.hooked"; }
# throwaway_drop_database <db> in the tree, optionally with a fault (call N, mode) and a hook (the database whose comment changes before the drop)
drop_try() {   # <db> <fault_n> <fault_mode> [hook_db]
  shim_reset
  ( cd "$TREE" && shim_env FAULT_N="$2" FAULT_MODE="$3" HOOK_DB="${4:-}" envs bash -c '. bin/throwaway-guard.sh; throwaway_drop_database "$1"' _ "$1" ) > "$T/drop.out" 2>&1
  DROP_RC=$?
}

{
  git rev-parse HEAD
  echo "tree under test: $mode = $TREE_REF; guard sha256 $([[ -f $TREE/bin/throwaway-guard.sh ]] && shasum -a 256 "$TREE/bin/throwaway-guard.sh" | cut -d' ' -f1 || echo absent); gate sha256 $(shasum -a 256 "$TREE/db/tests/mutation_gate.sh" | cut -d' ' -f1)"
  echo "server: docker run --rm postgres:16, published on 127.0.0.1:$PORT only, random password"
  state

  echo; echo "### item 1. CI-shaped: the postgres16 job's own steps (from the tree's workflow), on a FRESH cluster that the job's own step marks. The rollback steps create their databases the way the workflow says."
  PGPORT="$PORT" PGPASSWORD="$PW" "$SCRIPTS/ci-steps.sh" "$TREE" postgres16 2>&1 | tee "$T/ci.out" | cut -c1-230
  grep -q '^JOB RESULT: success' "$T/ci.out" && r=PASS || r=FAIL
  check 1 "$r" "every postgres16 step that runs without npm passes, including both rollback checks (a raw create database in the workflow makes them exit 2)"
  state
  for n in 008 009; do
    grep -q "STEP .*Rollback of $n .*: exit 0" "$T/ci.out" && r=PASS || r=FAIL
    check 1 "$r" "the rollback $n step ran and passed"
  done

  fresh_reset
  echo; echo "### the cluster is reset to a fresh one and marked, for the cases below"
  mark; state

  echo; echo "### item 2. the existence probe must not fail open: a database that is NOT the rig's, and ANY read of the cluster that fails, comes back empty or returns garbage, at every call number: it must never be dropped"
  bad=""
  for kind in none foreign; do
    for mode in fail empty garbage; do
      for N in 1 2 3 4 5 6; do
        dx createdb -U postgres portico_victim; qd portico_victim "create table keep(id int); insert into keep values (1)" > /dev/null
        [[ "$kind" == foreign ]] && q "comment on database portico_victim is 'somebody-else'" > /dev/null
        drop_try portico_victim "$N" "$mode"
        [[ "$(exists_db portico_victim)" == 1 ]] || bad="$bad [$kind/$mode/call$N: DROPPED]"
        reset_dbs
      done
    done
  done
  echo "   victims (uncommented, foreign comment) x faults (fail, empty, garbage) x call 1..6 = 36 runs; dropped: ${bad:-none}"
  [[ -z "$bad" ]] && r=PASS || r=FAIL
  check 2 "$r" "a database without the rig's comment survives a failed, empty or garbage read at every call number"
  echo "-- control: with NO fault, a database that carries the rig's comment IS dropped (the function works, the checks above are not vacuous)"
  dx createdb -U postgres portico_victim; q "comment on database portico_victim is 'portico:rig-database'" > /dev/null
  drop_try portico_victim 0 fail; echo "   exit $DROP_RC; exists afterwards: $(exists_db portico_victim)"
  check 2 "$(verdict "$(exists_db portico_victim)" 0)" "control: a rig-commented database is dropped"
  reset_dbs

  echo; echo "### item 3. the window between the check and the drop: (a) the check and the drop are one psql session, (b) a comment changed AFTER the check, just before the drop reaches the server, stops the drop"
  dx createdb -U postgres portico_victim; q "comment on database portico_victim is 'portico:rig-database'" > /dev/null
  drop_try portico_victim 0 fail
  nodrop="$(grep 'drop database' "$T/shim.log" | grep -vc 'shobj_description')"
  echo "   psql calls that contain 'drop database' WITHOUT the comment condition in the same call: $nodrop"
  check 3 "$(verdict "$nodrop" 0)" "no drop reaches the server except with its comment condition in the same session"
  reset_dbs
  dx createdb -U postgres portico_victim; q "comment on database portico_victim is 'portico:rig-database'" > /dev/null
  drop_try portico_victim 0 fail portico_victim
  echo "   hook fired: $([[ -f "$T/shim.hooked" ]] && echo yes || echo NO); exit $DROP_RC; exists afterwards: $(exists_db portico_victim); comment now: [$(comment_of portico_victim)]; said: $(grep -m1 -E 'Refusing' "$T/drop.out" | cut -c1-200)"
  [[ -f "$T/shim.hooked" ]] && r=PASS || r=FAIL
  check 3 "$r" "the test is not vacuous (the comment really was changed just before the drop)"
  check 3 "$(verdict "$(exists_db portico_victim)" 1)" "a database whose comment was changed after the check is not dropped"
  reset_dbs
  hdr="$(sed -n '1,60p' "$TREE/bin/throwaway-guard.sh")"
  grep -qi 'window' <<< "$hdr" && r=PASS || r=FAIL
  check 3 "$r" "the guard's header states the window that remains"

  echo; echo "### item 5. a database whose NAME fits but which carries no rig or e2e comment is unexpected"
  for c in none rig e2e foreign; do
    dx createdb -U postgres portico_probe
    case "$c" in rig) q "comment on database portico_probe is 'portico:rig-database'" ;; e2e) q "comment on database portico_probe is 'portico:e2e-throwaway'" ;; foreign) q "comment on database portico_probe is 'somebody-else'" ;; esac > /dev/null
    ( cd "$TREE" && envs bash -c '. bin/throwaway-guard.sh; throwaway_refuse_if_unexpected_databases' ) > "$T/u.out" 2>&1; rc=$?
    echo "   portico_probe, comment $c: exit $rc; $(head -1 "$T/u.out" | cut -c1-170)"
    case "$c" in rig|e2e) want=0 ;; *) want=2 ;; esac
    check 5 "$(verdict "$rc" "$want")" "name-matching database with comment '$c': exit $want"
    reset_dbs
  done
  echo "-- setup.sh on a cluster that holds such a database refuses (a database somebody made, named like a rig one)"
  dx createdb -U postgres portico_mine
  run s5 120 env DB=portico_guard ./setup.sh; echo "   RESULT: $RC; $(said)"
  grep -q 'Refusing' "$RLOG" && r=PASS || r=FAIL
  check 5 "$r" "setup.sh refuses beside an uncommented portico_mine"
  reset_dbs

  echo; echo "### items 4 and 7. the gate's drop_db and clone_db, taken from the tree's mutation_gate.sh (the helper block and nothing else), run against this server"
  G="$TREE/db/tests/mutation_gate.sh"
  { echo 'set -uo pipefail'; echo 'ADMIN_DB=postgres'; echo 'PREFIX=mg_1111111111_5'
    awk '/^# -+ shared helpers/{f=1} f{print} f&&/^clone_db\(\)/{c=1} c&&/^}/{exit}' "$G"; } > "$T/gatefn.sh"
  echo "   extracted $(wc -l < "$T/gatefn.sh") lines ($(grep -c '^[a-z_]*()' "$T/gatefn.sh") functions)"
  gate_call() {   # <function> <args...>: stdout+stderr in $T/g.out, exit in GRC, the shim's log in $T/shim.log
    shim_reset; shim_env FAULT_N=0 envs bash -c '. "$1"; shift; "$@"' _ "$T/gatefn.sh" "$@" > "$T/g.out" 2>&1; GRC=$?
  }
  echo "-- item 4: a database drop_db will not drop says so on stderr"
  dx createdb -U postgres zz_other
  gate_call drop_db zz_other; echo "   uncommented zz_other: exit $GRC; exists $(exists_db zz_other); said: $(head -1 "$T/g.out" | cut -c1-170)"
  [[ -s "$T/g.out" && "$(exists_db zz_other)" == 1 ]] && r=PASS || r=FAIL
  check 4 "$r" "drop_db on a database that is not the rig's: not dropped, and says why"
  dx createdb -U postgres mg_1111111111_5_x; q "comment on database mg_1111111111_5_x is 'somebody-else'" > /dev/null
  gate_call drop_db mg_1111111111_5_x; echo "   foreign-commented mg_1111111111_5_x (this run's prefix): exit $GRC; exists $(exists_db mg_1111111111_5_x); said: $(head -1 "$T/g.out" | cut -c1-170)"
  [[ -s "$T/g.out" && "$(exists_db mg_1111111111_5_x)" == 1 ]] && r=PASS || r=FAIL
  check 4 "$r" "drop_db on a prefixed database with another comment: not dropped, and says why"
  q "comment on database mg_1111111111_5_x is 'portico:rig-database'" > /dev/null
  gate_call drop_db mg_1111111111_5_x; echo "   rig-commented mg_1111111111_5_x: exit $GRC; exists $(exists_db mg_1111111111_5_x); output: [$(cat "$T/g.out")]"
  [[ ! -s "$T/g.out" && "$(exists_db mg_1111111111_5_x)" == 0 ]] && r=PASS || r=FAIL
  check 4 "$r" "control: a rig-commented database of this run is dropped, silently"
  gate_call drop_db mg_1111111111_5_nothere; echo "   a database that does not exist: exit $GRC; output: [$(cat "$T/g.out")]"
  [[ ! -s "$T/g.out" && "$GRC" == 0 ]] && r=PASS || r=FAIL
  check 4 "$r" "nothing to drop is not a refusal: silent, exit 0"
  reset_dbs
  echo "-- item 7: names are validated before any SQL"
  for bad in 'mg_1111111111_5_a"b' 'mg_1111111111_5_x; drop database postgres' 'MG_1111111111_5_Upper'; do
    gate_call drop_db "$bad"
    sqln="$(grep -c 'drop database' "$T/shim.log")"
    echo "   drop_db '$bad': exit $GRC; psql calls with 'drop database': $sqln; said: $(head -1 "$T/g.out" | cut -c1-120)"
    [[ "$GRC" != 0 && -s "$T/g.out" && "$sqln" == 0 ]] && r=PASS || r=FAIL
    check 7 "$r" "drop_db refuses the name $bad before running any drop"
  done
  for bad in 'bad"name' 'x; drop database postgres'; do
    gate_call clone_db template1 "$bad"
    sqln="$(grep -c 'create database' "$T/shim.log")"
    echo "   clone_db template1 '$bad': exit $GRC; psql calls with 'create database': $sqln; said: $(head -1 "$T/g.out" | cut -c1-120)"
    [[ "$GRC" != 0 && -s "$T/g.out" && "$sqln" == 0 ]] && r=PASS || r=FAIL
    check 7 "$r" "clone_db refuses the new name $bad before creating anything"
  done
  gate_call clone_db 'bad"source' mg_1111111111_5_ok
  sqln="$(grep -c 'create database' "$T/shim.log")"
  [[ "$GRC" != 0 && "$sqln" == 0 ]] && r=PASS || r=FAIL
  check 7 "$r" "clone_db refuses a bad SOURCE name too"
  gate_call clone_db template1 mg_1111111111_5_ok
  echo "   control: clone_db template1 mg_1111111111_5_ok: exit $GRC; exists $(exists_db mg_1111111111_5_ok); comment [$(comment_of mg_1111111111_5_ok)]"
  [[ "$GRC" == 0 && "$(exists_db mg_1111111111_5_ok)" == 1 ]] && r=PASS || r=FAIL
  check 7 "$r" "control: a valid clone works"
  reset_dbs

  echo; echo "### item 6. the comment layer's model is stated: it guards against mistakes, not people, because the database owner can set the comment"
  hdr="$(sed -n '1,60p' "$TREE/bin/throwaway-guard.sh")"
  grep -qi 'database owner can set the comment' <<< "$hdr" && r=PASS || r=FAIL
  check 6 "$r" "stated in the guard's header"
  grep -qi 'database owner can set the comment' "$TREE/tests/README.md" && r=PASS || r=FAIL
  check 6 "$r" "stated in tests/README.md"

  echo; echo "### item 8. the archived fixtures carry a do-not-run header"
  total=0; missing=""
  for f in "$TREE"/artifacts/mutation/proofs/*/fixture/setup-*.sh; do
    total=$((total + 1)); head -12 "$f" | grep -q 'DO NOT RUN' || missing="$missing $(basename "$(dirname "$(dirname "$f")")")/$(basename "$f")"
  done
  echo "   $total fixture scripts; without the header:${missing:- none}"
  [[ "$total" -gt 0 && -z "$missing" ]] && r=PASS || r=FAIL
  check 8 "$r" "every artifacts/mutation/proofs/*/fixture/setup-*.sh says DO NOT RUN"

  echo; echo "### item 9. a user type in template1 makes a cluster not fresh (every new database would inherit it)"
  fresh_reset
  dx psql -X -q -U postgres -d template1 -c "create type mood as enum ('sad', 'ok')" > /dev/null
  echo "-- template1 holds an enum type:"; mark; state
  ( cd "$TREE" && envs bash -c '. bin/throwaway-guard.sh; throwaway_freshness_problem' ) > "$T/f.out" 2>&1
  grep -qi 'template1' "$T/f.out" && r=PASS || r=FAIL
  check 9 "$r" "the freshness check names template1's user type: [$(head -1 "$T/f.out" | cut -c1-150)]"
  dx psql -X -q -U postgres -d template1 -c "drop type mood" > /dev/null
  q "comment on database postgres is ''" > /dev/null
  echo "-- control: the type is gone, the cluster is fresh and markable again:"; mark
  grep -q 'mark exit=0' <<< "$(mark 2>&1)" && r=PASS || r=FAIL
  check 9 "$r" "control: a fresh cluster is still markable"

  echo; echo "### CONTROL. setup.sh on the marked, fresh cluster still runs to the end (every database it makes carries the rig's comment)"
  fresh_reset; mark > /dev/null
  run s0 600 env DB=portico_guard ./setup.sh; echo "   RESULT: $RC; $(grep -m1 -E 'All [0-9]+ suites|TESTS FAILED|Refusing' "$RLOG")"
  grep -q 'All 9 suites passed' "$RLOG" && r=PASS || r=FAIL
  check control "$r" "setup.sh runs 9 suites to the end"
  reset_dbs

  echo; echo "SUMMARY: $PASSN PASS, $FAILN FAIL ($mode)"
} 2>&1 | norm | tee "$OUT"
