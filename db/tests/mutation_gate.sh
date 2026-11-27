#!/usr/bin/env bash
# Portico policy mutation gate.
#
# A security control that can be neutered without any test noticing is an untested control.
# This script makes that a machine check: it neuters every RLS policy, every SECURITY DEFINER
# function and every RLS-enabled table in schema public, one at a time, on its own database,
# and runs every registered suite against the mutant.
#
# Usage:
#   db/tests/mutation_gate.sh [--only-policy <table>.<name>]... [--only-function <name>]...
#                             [--only-table <table>]... [--only-grant <label>]... [--jobs N] [--setup-file PATH]
#                             [--migrations-dir DIR] [--out-root DIR] [--confirm-runs N]
#                             [--require-full] [--survivor-ledger FILE]
#   --survivor-ledger FILE  (full runs only) the survivor set must EQUAL the committed ledger (JSON: survivors[] with id, reason, owner,
#                     date; ids are the lines of survivors.txt). A survivor not listed fails; a listed survivor that is now killed (or
#                     gone) fails, so the ledger only shrinks. Inert and infra mutants are never ledgered: they fail the run.
#   --confirm-runs N  (default 3) a kill needs N reruns, each on a fresh clone of the mutant, that
#                     all fail with the SAME assertion line as the first run; else INFRA.
#   --require-full    exit 64 if any --only-* filter is given (use in CI).
#   A filtered run says so: "(filtered scope: N of M mutants)" on stdout and in the final line.
#
# Connection comes from the standard PG* env vars (PGHOST, PGPORT, PGUSER, PGPASSWORD). The
# connecting role must be a superuser (it builds databases and is "the migration superuser").
# GATE_ADMIN_DB (default postgres) is the maintenance database used for create/drop database.
#
# Flow
#   1. Build ONE template database from the migrations (ON_ERROR_STOP, in order), then enumerate
#      public policies (pg_policies), SECURITY DEFINER functions (pg_proc.prosecdef) and tables
#      with row level security. Anything of that kind outside public => exit 3 (not covered).
#   2. CONTROL FIRST: every suite on unmutated clones, JOBS copies in parallel (the same load
#      the mutants run under). Anything but fully green => exit 2 "CONTROL FAILED".
#   3. Mutants, one per object, each on its own clone:
#        policy:   alter policy ... using (true) / with check (true) by cmd (SELECT/DELETE using,
#                  INSERT with check, UPDATE/ALL both). Name, cmd, roles, permissive/restrictive
#                  untouched; verified after the alter.
#        function: alter function owner to the migration superuser; set search_path = public.
#                  Only those two change: other proconfig entries (lock_timeout, ...) are kept, and
#                  the post-state is checked as owner + the sorted set of entries.
#        table:    alter table ... no force row level security, disable row level security.
#   4. If the mutation changes nothing (state before == after) the mutant is INERT: the control
#      is absent or already in the mutated state, so no suite can ever kill it. Reported
#      separately from survivors; it still fails the gate.
#   5. Each suite runs on its OWN fresh clone of the (mutated) database.
#        KILLED    a suite printed a "FAIL " assertion failure, or exited 0 with the wrong pass
#                  count; and re-running that suite --confirm-runs times, each on a fresh clone
#                  of the same mutant, reproduced the same assertion every time. Sampling cannot
#                  tell a flake that fires only on the mutant from a real kill; it can only make
#                  a false kill improbable (about p^(N+1) for a flake firing with probability p).
#        SURVIVED  every suite green.
#        INFRA     anything else: a non-zero exit or ERROR without a "FAIL " marker, a failed
#                  extra seed, FATAL / too many clients / connection errors, a kill that does
#                  not reproduce. Never counted as killed. errors.txt, exit 3.
#      A suite that hits infrastructure trouble is retried only by re-cloning a fresh database.
#
# Suites: read from the SUITES array in setup.sh (name|file|expected|extra-seed), the single
# source of truth. --setup-file points at another copy. The number of parsed entries must equal
# the number of non-blank, non-comment lines in the block, else exit 3. Suite files resolve to
# db/tests/<file> and extra seeds from the repository root, unless given as absolute paths; a path
# that does not exist there is then looked up next to the --setup-file copy (portable fixtures).
#
# Database-level state is NOT copied by "create database ... template". After every clone this
# script re-applies each database-level statement the migrations make: revoke/grant ... on
# database <db>, alter database <db> ..., alter role/user ... in database <db> ... (migrations
# scanned with comments stripped; the database name is rewritten to the clone). The list is
# written to <run>/dbgrants.sql and echoed in control.log. Statements inside DO blocks (e.g. via
# current_database()) cannot be seen; the script warns if a migration mentions it.
#
# Scope filter: when any --only-* flag is given, only the listed objects are mutated (a kind
# with no flag is skipped). Matching is exact (fixed string), validated before the template is
# built and again against the enumeration. --only-function matches the name or full signature.
#
# Grant classes (each mutant is KILLED by a suite, SURVIVES, or is INFRA; they are enumerated from the catalog, so a grant that is already
# in place is never a mutant):
#   E  a function that is in a per-role EXECUTE list (not executable by PUBLIC, executable by a pinned role: portico_app, portico_auth,
#      portico_scanner, whichever exist) is granted to PUBLIC, and to each other pinned role that lacks it
#   W  a table on which portico_app lacks insert, update or delete (the revoke list) is granted that privilege to portico_app
#   R  a portico role (portico_app, portico_auth, portico_definer, portico_scanner) gains BYPASSRLS. Role attributes are CLUSTER-WIDE:
#      these run one at a time after the parallel phase, are reverted as each finishes, and every original flag is restored on exit (and
#      on INT, TERM and HUP). Never point the gate at a cluster that is not a throwaway.
#   D  each user trigger on a public table is dropped
# --only-grant <label> selects one (labels are in inventory-grants.tsv of a run directory).
#
# NOT mutated (out of scope): column grants, default privileges, other role attributes, table grants to roles other than portico_app,
# views, check constraints.
#
# Output: <out-root>/<UTC timestamp>-<short sha>/ (default artifacts/mutation):
#   survivors.txt inert.txt killed.txt errors.txt control.log SUMMARY.md mutants/<n>-<label>.log
#   inventory-policies.tsv inventory-functions.tsv inventory-tables.tsv dbgrants.sql
#
# Exit codes: 0 every mutant killed; 1 survivors and/or inert mutants; 2 CONTROL FAILED;
#             3 gate error (template build, parse mismatch, non-public objects, INFRA mutants);
#             64 usage error.
#
# Every database this script creates is named ${PREFIX}_* and is dropped by the script itself
# (drop database ... with (force)), per mutant as it finishes and again, anchored on the exact
# prefix, on exit. On INT/TERM/EXIT the worker process group is killed first.

set -uo pipefail

US=$'\x1f'   # field separator for spec/result lines; non-whitespace so empty fields survive `read`
SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
ROOT="$(cd "$(dirname "$SELF")/../.." && pwd)"
ADMIN_DB="${GATE_ADMIN_DB:-postgres}"
INFRA_RE='FATAL|too many clients|server closed the connection|terminating connection|could not connect|connection to server|connection to socket|out of shared memory|could not fork|No space left'

# ---------------------------------------------------------------- shared helpers

# quiet psql: maintenance and migration work runs at WARNING like setup.sh
q() { PGOPTIONS='-c client_min_messages=warning' psql -X -q -At -v ON_ERROR_STOP=1 "$@"; }

drop_db() { q -d "$ADMIN_DB" -c "drop database if exists \"$1\" with (force)" >/dev/null 2>&1; }

reapply_dbgrants() {   # <db>: re-apply database-level grants/revokes the migrations make
  [[ -s "${DBGRANTS_FILE:-}" ]] || return 0
  sed "s/__DB__/$1/g" "$DBGRANTS_FILE" | q -d "$ADMIN_DB" -f - >/dev/null
}

clone_db() {           # <source-db> <new-db>
  local i
  for i in 1 2 3 4 5; do
    if q -d "$ADMIN_DB" -c "create database \"$2\" template \"$1\"" >/dev/null 2>&1; then
      reapply_dbgrants "$2"; return $?
    fi
    drop_db "$2"   # a half-created clone must not linger
    sleep 1
  done
  return 1
}

# load_suites <setup-file>: fill SUITE_LIST from the SUITES array without sourcing setup.sh.
# Strict: every non-blank, non-comment line in the block must parse, else the parse is refused.
load_suites() {
  SUITE_LIST=()
  local line n=0 block
  local re='^[[:space:]]*"([^"|]+\|[^"|]+\|[0-9]+\|[^"|]*)"[[:space:]]*$'
  block="$(awk '/^SUITES=\(/{f=1;next} f&&/^\)/{f=0} f' "$1")"
  while IFS= read -r line; do
    [[ "$line" =~ ^[[:space:]]*$ || "$line" =~ ^[[:space:]]*# ]] && continue
    n=$((n + 1))
    if [[ "$line" =~ $re ]]; then SUITE_LIST+=("${BASH_REMATCH[1]}")
    else echo "SUITES parse: cannot parse line: $line" >&2; fi
  done <<< "$block"
  if [[ $n -eq 0 || ${#SUITE_LIST[@]} -ne $n ]]; then
    echo "SUITES parse mismatch in $1: $n entry lines in the block, ${#SUITE_LIST[@]} parsed" >&2
    return 1
  fi
}

# <file> <base-dir>: absolute as is; else base-dir/file; else (fixtures) next to the --setup-file copy
suite_path() {
  if [[ "$1" == /* ]]; then echo "$1"
  elif [[ -f "$2/$1" ]]; then echo "$2/$1"
  elif [[ -n "${SETUP_DIR:-}" && -f "$SETUP_DIR/$1" ]]; then echo "$SETUP_DIR/$1"
  else echo "$2/$1"; fi
}

# Kill confirmation compares the assertion line of each rerun with the first run's. DECISION:
#   uuids are normalised (a suite that seeds with gen_random_uuid() prints a different uuid every run
#   although it is the same assertion), digits are NOT (counts such as "expected 0, got 1" are the
#   behaviour being asserted; a changed number is a different observation, so the kill is unconfirmed),
#   and so are timestamps, random values and any other text. A line that varies is INFRA, never KILLED.
norm_line() { sed -E 's/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}/<uuid>/g' <<< "$1"; }

first_failure() {      # stdin: psql output -> first assertion failure (else first ERROR) line
  local all; all="$(grep -v 'NOTICE:  pass  ')"
  { grep -m1 'FAIL ' <<< "$all" || grep -m1 'ERROR' <<< "$all"; } \
    | head -1 | sed -e 's/^[[:space:]]*//' -e 's#^psql:[^:]*/#psql:#'
}

# run_file <db> <file>: sets RF_OUT, RF_STATUS. A single attempt; retries re-clone (run_suite).
run_file() { RF_OUT="$(psql -X -v ON_ERROR_STOP=1 -d "$1" -f "$2" 2>&1)"; RF_STATUS=$?; }

# run_suite_once <source-db> <tag> <suite-entry> <log>
# Clones <source-db> to a fresh database, loads the extra seed, runs the suite, drops the clone.
# Sets SR_STATE (ok|fail|infra), SR_NAME, SR_DETAIL, SR_COUNT.
run_suite_once() {
  local src=$1 tag=$2 entry=$3 log=$4 name file expected extra db passes
  IFS='|' read -r name file expected extra <<< "$entry"
  SR_NAME=$name; SR_STATE=infra; SR_DETAIL=""; SR_COUNT=0
  db="${PREFIX}_${tag}_${name}"
  if ! clone_db "$src" "$db" >>"$log" 2>&1; then
    SR_DETAIL="could not clone $src to $db"; drop_db "$db"; return 0
  fi
  if [[ -n "$extra" ]]; then
    run_file "$db" "$(suite_path "$extra" "$ROOT")"
    if [[ $RF_STATUS -ne 0 ]]; then
      { echo "---- suite $name: extra seed $extra FAILED (psql exit $RF_STATUS)"; echo "$RF_OUT"; } >>"$log"
      SR_DETAIL="extra seed $extra failed (psql exit $RF_STATUS): $(first_failure <<< "$RF_OUT")"
      drop_db "$db"; return 0
    fi
  fi
  run_file "$db" "$(suite_path "$file" "$TESTS_DIR")"
  passes="$(grep -c 'NOTICE:  pass  ' <<< "$RF_OUT" || true)"
  SR_COUNT=$passes
  if [[ $RF_STATUS -eq 2 ]]; then
    SR_DETAIL="psql connection failure (exit 2)"
  elif grep -v 'NOTICE:  pass  ' <<< "$RF_OUT" | grep -Eq "$INFRA_RE"; then
    SR_DETAIL="infrastructure error in output: $(grep -v 'NOTICE:  pass  ' <<< "$RF_OUT" | grep -E -m1 "$INFRA_RE" | cut -c1-200)"
  elif [[ $RF_STATUS -eq 0 ]]; then
    if [[ $passes -eq $expected ]]; then SR_STATE=ok
    else SR_STATE=fail; SR_DETAIL="pass count $passes != expected $expected (psql exit 0)"; fi
  elif grep -v 'NOTICE:  pass  ' <<< "$RF_OUT" | grep -q 'FAIL '; then
    SR_STATE=fail; SR_DETAIL="$(first_failure <<< "$RF_OUT")"
  else
    SR_DETAIL="psql exit $RF_STATUS without a FAIL assertion: $(first_failure <<< "$RF_OUT")"
  fi
  { echo "---- suite $name: $SR_STATE, passes $passes/$expected, psql exit $RF_STATUS${SR_DETAIL:+  [$SR_DETAIL]}"; echo "$RF_OUT"; } >>"$log"
  drop_db "$db"
}

# run_suite: as run_suite_once, but infrastructure trouble is retried ONCE on a fresh clone.
run_suite() {
  run_suite_once "$@"
  if [[ "$SR_STATE" == infra ]]; then
    echo "---- infra trouble ($SR_DETAIL); retrying on a freshly cloned database" >>"$4"
    run_suite_once "$@"
  fi
}

# ---------------------------------------------------------------- workers

control_worker() {     # <k>: every suite on this copy's own clone of the template
  local k=$1 s
  local log="$RUN_DIR/control/$k.log" res="$RUN_DIR/control/$k.res"
  : > "$log"; : > "$res"
  for s in "${SUITE_LIST[@]}"; do
    run_suite "$TPL" "c$k" "$s" "$log"
    printf '%s\n' "$SR_NAME$US$SR_STATE$US$SR_COUNT$US$SR_DETAIL" >> "$res"
  done
}

worker() {
  local spec=$1 idx kind label cmd sql expected safe log M pre post t p suite_entry stq
  IFS=$US read -r idx kind label cmd sql expected < "$spec"
  safe="$(tr -c 'A-Za-z0-9_.-' '_' <<< "$label")"
  log="$RUN_DIR/mutants/${idx}-${kind}-${safe}.log"
  M="${PREFIX}_m${idx}"
  local res="$RUN_DIR/results/${idx}.res"
  finish() { printf '%s\n' "$1$US$kind$US$label$US$cmd$US$2$US$3" > "$res"; [[ -n "${R_REVERT:-}" ]] && q -d "$ADMIN_DB" -c "alter role \"$R_REVERT\" nobypassrls" >/dev/null 2>&1; drop_db "$M"; }

  { echo "mutant $idx  kind=$kind  target=$label  cmd/name=$cmd"; echo "mutation: $sql"; } > "$log"
  if ! clone_db "$TPL" "$M" >>"$log" 2>&1; then
    echo "INFRA: could not clone template" >>"$log"; finish INFRA "" "could not clone template"; return 0
  fi

  # state before, mutation, state after (fidelity check: the mutation did what it claims)
  case "$kind" in
    P) t="${label%%.*}"; p="${label#*.}"
       stq="select format('%s|%s|%s|%s|%s', cmd, roles, permissive, coalesce(qual,''), coalesce(with_check,'')) from pg_policies where schemaname='public' and tablename=:'t' and policyname=:'p'" ;;
    F) # state = owner | every proconfig entry, sorted (a set; entry order is irrelevant)
       stq="select coalesce(pg_get_userbyid(proowner),'?') || '|' || coalesce((select string_agg(c, ',' order by c) from unnest(proconfig) c), '') from pg_proc where oid = to_regprocedure(:'sig')"
       # The mutation changes ONLY the owner and the search_path entry. Expected post-state = the
       # pre-state's entries with search_path replaced by 'public' (added if absent); every other
       # setting (lock_timeout, ...) is kept.
       expected="$(q -d "$M" -v sig="$label" <<< "select current_user || '|' || (select string_agg(c, ',' order by c) from (select c from unnest(coalesce(proconfig, '{}'::text[])) c where c not like 'search_path=%' union all select 'search_path=public') s) from pg_proc where oid = to_regprocedure(:'sig')")" ;;
    T) stq="select relrowsecurity::int::text || '|' || relforcerowsecurity::int::text from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relname = :'t'"
       t="$label" ;;
    E) g1="${label% to *}"; g2="${label##* to }"      # signature, grantee
       stq="select coalesce(has_function_privilege(:'g2', to_regprocedure(:'g1'), 'execute'), false)::text" ;;
    W) g1="${label%% on *}"; g3="${label#* on }"; g2="${g3% to *}"; g3="${g3##* to }"      # privilege, table, role
       stq="select has_table_privilege(:'g3', ('public.' || quote_ident(:'g2'))::regclass, :'g1')::text" ;;
    R) g1="$label"
       stq="select rolbypassrls::text from pg_roles where rolname = :'g1'" ;;
    D) g1="${label%% on *}"; g2="${label##* on }"      # trigger, table
       stq="select count(*)::text from pg_trigger t join pg_class c on c.oid = t.tgrelid where t.tgname = :'g1' and c.relname = :'g2' and not t.tgisinternal" ;;
  esac
  pre="$(q -d "$M" -v t="${t:-}" -v p="${p:-}" -v sig="$label" -v g1="${g1:-}" -v g2="${g2:-}" -v g3="${g3:-}" <<< "$stq")"
  if ! q -d "$M" -c "$sql" >>"$log" 2>&1; then
    echo "INFRA: mutation failed to apply" >>"$log"; finish INFRA "" "mutation failed to apply"; return 0
  fi
  [[ $kind == R && "$pre" == false ]] && R_REVERT="$g1"     # finish() reverts it; the main script also restores every role on exit
  post="$(q -d "$M" -v t="${t:-}" -v p="${p:-}" -v sig="$label" -v g1="${g1:-}" -v g2="${g2:-}" -v g3="${g3:-}" <<< "$stq")"
  if [[ "$post" != "$expected" ]]; then
    echo "INFRA: post-mutation state '$post' != expected '$expected'" >>"$log"
    finish INFRA "" "post-mutation state '$post' != expected '$expected'"; return 0
  fi
  if [[ "$pre" == "$post" ]]; then
    echo "INERT: the mutation changes nothing (state before == after: $pre). The control is absent or already in the mutated state; no suite can kill this mutant." >>"$log"
    finish INERT "" "state unchanged by the mutation: $pre"; return 0
  fi
  echo "state before: $pre"$'\n'"state after:  $post" >>"$log"

  # every suite on its own fresh clone of the mutated database
  local infra="" nf=0 j fail_names=() fail_lines=() fail_entries=() unrep=""
  for suite_entry in "${SUITE_LIST[@]}"; do
    run_suite "$M" "m${idx}" "$suite_entry" "$log"
    case "$SR_STATE" in
      fail)  fail_names+=("$SR_NAME"); fail_lines+=("$SR_DETAIL"); fail_entries+=("$suite_entry"); nf=$((nf + 1)) ;;
      infra) infra="$SR_NAME: $SR_DETAIL" ;;
    esac
  done
  if [[ $nf -gt 0 ]]; then
    # a kill counts only if it reproduces on a fresh clone of the same mutant: the first failing
    # suite that reproduces is the killer; none reproducing => INFRA
    # Confirmation = CONFIRM_RUNS reruns, each on its own fresh clone of the mutant, and EVERY rerun
    # must fail with the SAME assertion line as the first run. Otherwise that suite's kill is unconfirmed.
    j=0
    while [[ $j -lt $nf ]]; do
      local r=1 ok=1
      while [[ $r -le $CONFIRM_RUNS ]]; do
        echo "---- confirming kill ($r of $CONFIRM_RUNS): re-running suite ${fail_names[$j]} on a fresh clone of the mutant" >>"$log"
        run_suite "$M" "m${idx}r$r" "${fail_entries[$j]}" "$log"
        if [[ "$SR_STATE" != fail || "$(norm_line "$SR_DETAIL")" != "$(norm_line "${fail_lines[$j]}")" ]]; then
          ok=0
          unrep="${unrep}${unrep:+; }${fail_names[$j]} (rerun $r of $CONFIRM_RUNS: $SR_STATE ${SR_DETAIL:-passed}); first run: ${fail_lines[$j]}"
          break
        fi
        r=$((r + 1))
      done
      if [[ $ok -eq 1 ]]; then
        echo "RESULT: KILLED by suite ${fail_names[$j]} (reproduced $CONFIRM_RUNS of $CONFIRM_RUNS reruns): ${fail_lines[$j]}" >>"$log"
        finish KILLED "${fail_names[$j]}" "${fail_lines[$j]}"; return 0
      fi
      j=$((j + 1))
    done
    echo "RESULT: INFRA kill did not reproduce: $unrep" >>"$log"
    finish INFRA "${fail_names[0]}" "kill did not reproduce: $unrep"
  elif [[ -n "$infra" ]]; then
    echo "RESULT: INFRA $infra" >>"$log"; finish INFRA "" "$infra"
  else
    echo "RESULT: SURVIVED (all ${#SUITE_LIST[@]} suites green on the mutant)" >>"$log"; finish SURVIVED "" ""
  fi
}

case "${1:-}" in
  __worker)  load_suites "$SETUP_FILE" || exit 3; worker "$2"; exit 0 ;;
  __control) load_suites "$SETUP_FILE" || exit 3; control_worker "$2"; exit 0 ;;
esac

# ---------------------------------------------------------------- main

ONLY_POLICIES=(); ONLY_FUNCTIONS=(); ONLY_TABLES=(); ONLY_GRANTS=()
JOBS=8
CONFIRM_RUNS=3
REQUIRE_FULL=0
SURVIVOR_LEDGER=""
SETUP_FILE="$ROOT/setup.sh"
MIGRATIONS_DIR="$ROOT/db/migrations"
OUT_ROOT="$ROOT/artifacts/mutation"
usage() { sed -n '2,12p' "$SELF" | sed 's/^# \{0,1\}//'; }
need_value() { [[ $# -ge 2 && "$2" != --* ]] || { echo "option $1 needs a value" >&2; usage >&2; exit 64; }; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    --only-policy)    need_value "$@"; ONLY_POLICIES+=("$2"); shift 2 ;;
    --only-function)  need_value "$@"; ONLY_FUNCTIONS+=("$2"); shift 2 ;;
    --only-table)     need_value "$@"; ONLY_TABLES+=("$2"); shift 2 ;;
    --only-grant)     need_value "$@"; ONLY_GRANTS+=("$2"); shift 2 ;;
    --jobs)           need_value "$@"; JOBS="$2"; shift 2 ;;
    --confirm-runs)   need_value "$@"; CONFIRM_RUNS="$2"; shift 2 ;;
    --require-full)   REQUIRE_FULL=1; shift ;;
    --survivor-ledger) need_value "$@"; SURVIVOR_LEDGER="$2"; shift 2 ;;
    --setup-file)     need_value "$@"; SETUP_FILE="$2"; shift 2 ;;
    --migrations-dir) need_value "$@"; MIGRATIONS_DIR="$2"; shift 2 ;;
    --out-root)       need_value "$@"; OUT_ROOT="$2"; shift 2 ;;
    -h|--help)        usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage >&2; exit 64 ;;
  esac
done
[[ "$JOBS" =~ ^[0-9]+$ && "$JOBS" -ge 1 ]] || { echo "--jobs must be a positive integer" >&2; exit 64; }
[[ "$CONFIRM_RUNS" =~ ^[0-9]+$ && "$CONFIRM_RUNS" -ge 1 ]] || { echo "--confirm-runs must be a positive integer" >&2; exit 64; }
[[ -f "$SETUP_FILE" ]] || { echo "setup file not found: $SETUP_FILE" >&2; exit 64; }
SETUP_FILE="$(cd "$(dirname "$SETUP_FILE")" && pwd)/$(basename "$SETUP_FILE")"
SETUP_DIR="$(dirname "$SETUP_FILE")"
[[ -d "$MIGRATIONS_DIR" ]] || { echo "migrations dir not found: $MIGRATIONS_DIR" >&2; exit 64; }
# filter syntax, validated before anything is built (existence is checked against the enumeration)
ident='[A-Za-z_][A-Za-z0-9_$]*'
for x in ${ONLY_POLICIES[@]+"${ONLY_POLICIES[@]}"}; do
  [[ "$x" =~ ^$ident\.$ident$ ]] || { echo "--only-policy '$x': expected exactly <table>.<name> (no wildcards)" >&2; exit 64; }
done
for x in ${ONLY_FUNCTIONS[@]+"${ONLY_FUNCTIONS[@]}"}; do
  [[ "$x" =~ ^$ident(\(.*\))?$ && "$x" != *'*'* && "$x" != *'%'* ]] || { echo "--only-function '$x': expected a function name or full signature (no wildcards)" >&2; exit 64; }
done
for x in ${ONLY_TABLES[@]+"${ONLY_TABLES[@]}"}; do
  [[ "$x" =~ ^$ident$ ]] || { echo "--only-table '$x': expected a plain table name (no wildcards)" >&2; exit 64; }
done
TESTS_DIR="$ROOT/db/tests"
FILTERED=0
if [[ ${#ONLY_POLICIES[@]} -gt 0 || ${#ONLY_FUNCTIONS[@]} -gt 0 || ${#ONLY_TABLES[@]} -gt 0 || ${#ONLY_GRANTS[@]} -gt 0 ]]; then FILTERED=1; fi
if [[ -n "$SURVIVOR_LEDGER" ]]; then
  [[ -f "$SURVIVOR_LEDGER" ]] || { echo "survivor ledger not found: $SURVIVOR_LEDGER" >&2; exit 64; }
  SURVIVOR_LEDGER="$(cd "$(dirname "$SURVIVOR_LEDGER")" && pwd)/$(basename "$SURVIVOR_LEDGER")"
  if [[ $FILTERED -eq 1 ]]; then echo "--survivor-ledger describes the FULL survivor set; it cannot be combined with --only-* filters" >&2; exit 64; fi
fi
if [[ $REQUIRE_FULL -eq 1 && $FILTERED -eq 1 ]]; then
  echo "--require-full given together with --only-* filter(s): a filtered run does not cover every control. Use a full run." >&2
  exit 64
fi

START=$SECONDS
SHA="$(git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo nogit)"
DIRTY="$(git -C "$ROOT" status --porcelain -- db setup.sh 2>/dev/null)"
if command -v sha256sum >/dev/null 2>&1; then GATE_SHA256="$(sha256sum "$SELF" | cut -d' ' -f1)"
else GATE_SHA256="$(shasum -a 256 "$SELF" | cut -d' ' -f1)"; fi
RUN_ID="$(date -u +%Y%m%dT%H%M%SZ)-$SHA"
RUN_DIR="$OUT_ROOT/$RUN_ID"
mkdir -p "$RUN_DIR/mutants" "$RUN_DIR/results" "$RUN_DIR/work" "$RUN_DIR/control"
RUN_DIR="$(cd "$RUN_DIR" && pwd)"
PREFIX="mg_$(date -u +%s)_$$"
TPL="${PREFIX}_tpl"
DBGRANTS_FILE="$RUN_DIR/dbgrants.sql"
XPID=""
export US ROOT ADMIN_DB RUN_DIR PREFIX TPL SETUP_FILE SETUP_DIR TESTS_DIR DBGRANTS_FILE INFRA_RE CONFIRM_RUNS

sweep() {   # drop every database of THIS run, anchored on the exact prefix
  local d
  for d in $(q -d "$ADMIN_DB" -c "select datname from pg_database where datname ~ '^${PREFIX}_'" 2>/dev/null); do
    drop_db "$d"
  done
}
# Class R changes role attributes for the WHOLE cluster. The original BYPASSRLS flags are recorded after the template is built, and put back here and after the R phase.
restore_roles() {
  [[ -s "$RUN_DIR/roles-original.txt" ]] || return 0
  local r b
  while IFS='|' read -r r b; do
    if [[ "$b" == f ]]; then q -d "$ADMIN_DB" -c "alter role \"$r\" nobypassrls" >/dev/null 2>&1; fi
  done < "$RUN_DIR/roles-original.txt"
}
cleanup() {
  local rc=$?
  trap - EXIT INT TERM HUP
  if [[ -n "$XPID" ]]; then
    kill -TERM -- "-$XPID" 2>/dev/null; sleep 1; kill -KILL -- "-$XPID" 2>/dev/null
  fi
  restore_roles   # after the workers are gone, so none can flip a role again behind it
  sweep; sleep 1; sweep
  exit $rc
}
trap cleanup EXIT
trap 'exit 130' INT TERM
trap 'exit 129' HUP
echo "    database prefix for this run: ${PREFIX}_"

# run_parallel <mode> <nul-separated-args-file>: workers in their own process group
run_parallel() {
  set -m
  xargs -0 -n1 -P "$JOBS" "$SELF" "$1" < "$2" &
  XPID=$!
  wait "$XPID"
  XPID=""
  set +m
}

echo "==> mutation gate $RUN_ID (jobs=$JOBS)"
load_suites "$SETUP_FILE" || exit 3
echo "    suites from $SETUP_FILE: ${#SUITE_LIST[@]}"
for s in "${SUITE_LIST[@]}"; do echo "      $s"; done
for s in "${SUITE_LIST[@]}"; do
  IFS='|' read -r n f e x <<< "$s"
  [[ -f "$(suite_path "$f" "$TESTS_DIR")" ]] || { echo "suite file missing: $(suite_path "$f" "$TESTS_DIR")" >&2; exit 3; }
  [[ -z "$x" || -f "$(suite_path "$x" "$ROOT")" ]] || { echo "extra seed missing: $(suite_path "$x" "$ROOT")" >&2; exit 3; }
done
if ! q -d "$ADMIN_DB" -c "select 1" >/dev/null 2>&1; then echo "cannot connect to postgres (PG* env)" >&2; exit 3; fi
[[ "$(q -d "$ADMIN_DB" -c "select rolsuper from pg_roles where rolname = current_user")" == t ]] \
  || { echo "connecting role must be a superuser" >&2; exit 3; }
PGVER="$(q -d "$ADMIN_DB" -c "select version()")"
MIGRATION_SU="$(q -d "$ADMIN_DB" -c "select current_user")"

# ---- database-level state the migrations make (not inherited by template clones)
perl -0777 -ne '
  s/--[^\n]*//g;
  while (/((?:revoke|grant)\b[^;]*?\bon\s+database\s+[^\s;]+[^;]*;|alter\s+database\s+[^\s;]+[^;]*;|alter\s+(?:role|user)\b[^;]*?\bin\s+database\s+[^\s;]+[^;]*;)/gis) {
    my $s = $1;
    $s =~ s/(\b(?:on|in)\s+database\s+)[^\s;]+/$1"__DB__"/is;
    $s =~ s/^(alter\s+database\s+)[^\s;]+/$1"__DB__"/is;
    print "$s\n";
  }' "$MIGRATIONS_DIR"/*.sql > "$DBGRANTS_FILE"
DBG_WARN=""
if grep -qi 'current_database' "$MIGRATIONS_DIR"/*.sql; then
  DBG_WARN="WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan."
fi

# ---- template
echo "==> building template $TPL from $MIGRATIONS_DIR/*.sql"
q -d "$ADMIN_DB" -c "create database \"$TPL\"" || { echo "cannot create template database" >&2; exit 3; }
: > "$RUN_DIR/template-build.log"
for f in "$MIGRATIONS_DIR"/*.sql; do
  echo "    $(basename "$f")"
  if ! PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$TPL" -f "$f" >>"$RUN_DIR/template-build.log" 2>&1; then
    echo "TEMPLATE BUILD FAILED on $f; see $RUN_DIR/template-build.log" >&2; tail -5 "$RUN_DIR/template-build.log" >&2; exit 3
  fi
done

q -d "$ADMIN_DB" -c "select rolname || '|' || rolbypassrls::text from pg_roles where rolname in ('portico_app','portico_auth','portico_definer','portico_scanner') order by 1" | sed 's/|true$/|t/; s/|false$/|f/' > "$RUN_DIR/roles-original.txt"
# ---- coverage guard: anything outside public is not covered by this gate
NONPUBLIC="$(q -d "$TPL" -c "
  select 'policy ' || schemaname || '.' || tablename || '.' || policyname from pg_policies where schemaname <> 'public'
  union all
  select 'security definer function ' || p.oid::regprocedure::text from pg_proc p join pg_namespace n on n.oid = p.pronamespace
   where p.prosecdef and n.nspname not in ('public', 'pg_catalog', 'information_schema')
  union all
  select 'row level security table ' || n.nspname || '.' || c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
   where c.relkind in ('r','p') and (c.relrowsecurity or c.relforcerowsecurity)
     and n.nspname not in ('public', 'pg_catalog', 'information_schema')")"
if [[ -n "$NONPUBLIC" ]]; then
  echo "GATE COVERAGE ERROR: security objects outside schema public; this gate does not yet cover them:" >&2
  sed 's/^/  /' <<< "$NONPUBLIC" >&2
  exit 3
fi

# ---- enumerate
q -d "$TPL" -F $'\t' -c "
  select format('%I.%I', schemaname, tablename), policyname, cmd, roles::text,
         case when permissive = 'PERMISSIVE' then 'permissive' else 'restrictive' end,
         regexp_replace(coalesce(qual, '<null>'), '\s+', ' ', 'g'),
         regexp_replace(coalesce(with_check, '<null>'), '\s+', ' ', 'g')
  from pg_policies where schemaname = 'public' order by tablename, policyname" \
  | { printf 'table\tname\tcmd\troles\tkind\tqual\twith_check\n'; cat; } > "$RUN_DIR/inventory-policies.tsv"
q -d "$TPL" -F $'\t' -c "
  select p.oid::regprocedure::text, pg_get_userbyid(p.proowner), coalesce(p.proconfig::text, '<none>')
  from pg_proc p join pg_namespace n on n.oid = p.pronamespace
  where n.nspname = 'public' and p.prosecdef order by 1" \
  | { printf 'signature\towner\tproconfig\n'; cat; } > "$RUN_DIR/inventory-functions.tsv"
q -d "$TPL" -F $'\t' -c "
  select format('%I.%I', n.nspname, c.relname), c.relrowsecurity, c.relforcerowsecurity
  from pg_class c join pg_namespace n on n.oid = c.relnamespace
  where n.nspname = 'public' and c.relkind in ('r','p') and (c.relrowsecurity or c.relforcerowsecurity) order by 1" \
  | { printf 'table\trowsecurity\tforce\n'; cat; } > "$RUN_DIR/inventory-tables.tsv"
N_POL_ALL=$(( $(wc -l < "$RUN_DIR/inventory-policies.tsv") - 1 ))
N_FN_ALL=$(( $(wc -l < "$RUN_DIR/inventory-functions.tsv") - 1 ))
N_TB_ALL=$(( $(wc -l < "$RUN_DIR/inventory-tables.tsv") - 1 ))
echo "    enumerated $N_POL_ALL policies, $N_FN_ALL SECURITY DEFINER functions, $N_TB_ALL RLS tables in public"

# ---- mutant list (generated now so filters can be validated before the control run)
ALL="$RUN_DIR/work/all-mutants.txt"
q -d "$TPL" -F "$US" -c "
  select * from (
    select 'P' k, format('%s.%s', tablename, policyname) l, cmd c,
      format('alter policy %I on %I.%I%s', policyname, schemaname, tablename,
        case when cmd in ('SELECT','DELETE') then ' using (true)'
             when cmd = 'INSERT' then ' with check (true)'
             else ' using (true) with check (true)' end) s,
      format('%s|%s|%s|%s|%s', cmd, roles::text,
        case when permissive = 'PERMISSIVE' then 'PERMISSIVE' else 'RESTRICTIVE' end,
        case when cmd = 'INSERT' then '' else 'true' end,
        case when cmd in ('SELECT','DELETE') then '' else 'true' end) e
    from pg_policies where schemaname = 'public'
    union all
    select 'F', p.oid::regprocedure::text, p.proname,
      format('alter function %s owner to %I; alter function %s set search_path = public',
             p.oid::regprocedure, current_user, p.oid::regprocedure),
      ''   -- expected post-state is computed per mutant from its pre-state (see worker)
    from pg_proc p join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'public' and p.prosecdef
    union all
    select 'T', c.relname::text, '',
      format('alter table %I.%I no force row level security, disable row level security', n.nspname, c.relname),
      '0|0'
    from pg_class c join pg_namespace n on n.oid = c.relnamespace
    where n.nspname = 'public' and c.relkind in ('r','p') and (c.relrowsecurity or c.relforcerowsecurity)
    union all
    -- class E: a function in a per-role EXECUTE list (not executable by PUBLIC, executable by a pinned role) is made executable by PUBLIC,
    -- and by each OTHER pinned role that lacks it. label is signature, to, grantee
    select 'E', f.sig || ' to ' || t.grantee, 'execute',
      format('grant execute on function %s to %s', f.sig, t.gident), 'true'
    from (select p.oid, p.oid::regprocedure::text sig from pg_proc p
          where p.pronamespace = 'public'::regnamespace and p.prokind = 'f'
            and not has_function_privilege('public', p.oid, 'execute')
            and not exists (select 1 from pg_depend d where d.objid = p.oid and d.deptype = 'e')
            and exists (select 1 from pg_roles r where r.rolname in ('portico_app','portico_auth','portico_scanner') and has_function_privilege(r.rolname, p.oid, 'execute'))) f
    cross join lateral (
      select 'public' grantee, 'public' gident
      union all
      select r.rolname, quote_ident(r.rolname) from pg_roles r
      where r.rolname in ('portico_app','portico_auth','portico_scanner') and not has_function_privilege(r.rolname, f.oid, 'execute')) t
    union all
    -- class W: a table where portico_app lacks insert, update or delete (the revoke list) is granted that privilege. label is priv, on, table, to portico_app
    select 'W', p.priv || ' on ' || c.relname || ' to portico_app', p.priv,
      format('grant %s on table public.%I to portico_app', p.priv, c.relname), 'true'
    from pg_class c cross join unnest(array['insert','update','delete']) p(priv)
    where c.relnamespace = 'public'::regnamespace and c.relkind = 'r' and not has_table_privilege('portico_app', c.oid, p.priv)
    union all
    -- class R: a portico role gains BYPASSRLS. Role attributes are CLUSTER-WIDE, so these run alone, after the parallel phase. label is the role name
    select 'R', r.rolname, '', format('alter role %I bypassrls', r.rolname), 'true'
    from pg_roles r where r.rolname in ('portico_app','portico_auth','portico_definer','portico_scanner')
    union all
    -- class D: each user trigger on a public table is dropped. label is trigger, on, table
    select 'D', t.tgname || ' on ' || c.relname, 'drop',
      format('drop trigger %I on public.%I', t.tgname, c.relname), '0'
    from pg_trigger t join pg_class c on c.oid = t.tgrelid
    where not t.tgisinternal and c.relnamespace = 'public'::regnamespace
  ) m order by case k when 'P' then 1 when 'F' then 2 when 'T' then 3 when 'E' then 4 when 'W' then 5 when 'R' then 6 else 7 end, l" > "$ALL"
awk -F "$US" '$1 ~ /^[EWRD]$/ {print $1 "\t" $2 "\t" $4}' "$ALL" | { printf 'class\tlabel\tsql\n'; cat; } > "$RUN_DIR/inventory-grants.tsv"
N_GR_ALL=$(( $(wc -l < "$RUN_DIR/inventory-grants.tsv") - 1 ))
echo "    enumerated $N_GR_ALL grant-class mutants (E execute, W table write, R role bypassrls, D trigger drop)"

for x in ${ONLY_POLICIES[@]+"${ONLY_POLICIES[@]}"}; do
  X="$x" awk -F "$US" '$1=="P" && $2==ENVIRON["X"]{f=1} END{exit !f}' "$ALL" \
    || { echo "--only-policy $x matches no public policy (exact <table>.<name>)" >&2; exit 64; }
done
for x in ${ONLY_FUNCTIONS[@]+"${ONLY_FUNCTIONS[@]}"}; do
  X="$x" awk -F "$US" '$1=="F" && ($3==ENVIRON["X"] || $2==ENVIRON["X"]){f=1} END{exit !f}' "$ALL" \
    || { echo "--only-function $x matches no SECURITY DEFINER function in public" >&2; exit 64; }
done
for x in ${ONLY_TABLES[@]+"${ONLY_TABLES[@]}"}; do
  X="$x" awk -F "$US" '$1=="T" && $2==ENVIRON["X"]{f=1} END{exit !f}' "$ALL" \
    || { echo "--only-table $x matches no RLS table in public" >&2; exit 64; }
done
for x in ${ONLY_GRANTS[@]+"${ONLY_GRANTS[@]}"}; do
  X="$x" awk -F "$US" '$1 ~ /^[EWRD]$/ && $2==ENVIRON["X"]{f=1} END{exit !f}' "$ALL" \
    || { echo "--only-grant '$x' matches no grant-class mutant (exact label, see inventory-grants.tsv in a run directory)" >&2; exit 64; }
done

# ---- CONTROL FIRST, under the same concurrency the mutants will run at
echo "==> control: every suite on $JOBS unmutated clones of the template in parallel"
CONTROL_LOG="$RUN_DIR/control.log"
{
  echo "control run $RUN_ID  postgres: $PGVER  copies in parallel: $JOBS"
  echo "database-level statements re-applied after every clone (from $MIGRATIONS_DIR):"
  if [[ -s "$DBGRANTS_FILE" ]]; then sed 's/^/  /' "$DBGRANTS_FILE"; else echo "  none (no 'on database' grant/revoke, 'alter database' or 'alter role ... in database' in the migrations)"; fi
  [[ -n "$DBG_WARN" ]] && echo "  $DBG_WARN"
  echo
} > "$CONTROL_LOG"
: > "$RUN_DIR/work/control-list"
k=1; while [[ $k -le $JOBS ]]; do printf '%s\0' "$k" >> "$RUN_DIR/work/control-list"; k=$((k + 1)); done
run_parallel __control "$RUN_DIR/work/control-list"
CONTROL_OK=1
CONTROL_FAILS=()
for s in "${SUITE_LIST[@]}"; do
  IFS='|' read -r n f e x <<< "$s"
  okc=0; badc=0; detail=""; cnt=""
  k=1
  while [[ $k -le $JOBS ]]; do
    line="$(grep "^$n$US" "$RUN_DIR/control/$k.res" 2>/dev/null | head -1)"
    if [[ -z "$line" ]]; then badc=$((badc + 1)); detail="${detail:-no result recorded for copy $k}"
    else
      IFS=$US read -r _n st ct dt <<< "$line"
      if [[ "$st" == ok ]]; then okc=$((okc + 1)); cnt="$ct"; else badc=$((badc + 1)); detail="${detail:-copy $k: $st: $dt}"; fi
    fi
    k=$((k + 1))
  done
  printf '    %-18s %s/%s passes  %s/%s copies ok\n' "$n" "${cnt:-?}" "$e" "$okc" "$JOBS"
  if [[ $badc -gt 0 ]]; then CONTROL_OK=0; CONTROL_FAILS+=("$n: $badc of $JOBS control copies not green: $detail"); fi
done
k=1; while [[ $k -le $JOBS ]]; do { echo "================ control copy $k ================"; cat "$RUN_DIR/control/$k.log" 2>/dev/null; } >> "$CONTROL_LOG"; k=$((k + 1)); done
if [[ $CONTROL_OK -ne 1 ]]; then
  {
    echo "# Mutation gate $RUN_ID"; echo
    echo "**CONTROL FAILED** on the unmutated schema. No mutant was run. See control.log."; echo
    for c in "${CONTROL_FAILS[@]}"; do echo "- $c"; done
  } > "$RUN_DIR/SUMMARY.md"
  echo "CONTROL FAILED: the unmutated database is not green, so no mutant result would mean anything." >&2
  for c in "${CONTROL_FAILS[@]}"; do echo "  $c" >&2; done
  echo "---- control.log (failing output) ----" >&2
  grep -E 'suite .*: (fail|infra)|FAIL |ERROR' "$CONTROL_LOG" | grep -v 'NOTICE:  pass  ' | head -20 >&2
  echo "full log: $CONTROL_LOG" >&2
  exit 2
fi
echo "    control GREEN: all ${#SUITE_LIST[@]} suites at their expected counts in all $JOBS copies"

# ---- select mutants
keep_line() {   # <kind> <label> <name-field>
  local x
  if [[ $FILTERED -eq 0 ]]; then return 0; fi
  case "$1" in
    P) for x in ${ONLY_POLICIES[@]+"${ONLY_POLICIES[@]}"}; do [[ "$x" == "$2" ]] && return 0; done ;;
    F) for x in ${ONLY_FUNCTIONS[@]+"${ONLY_FUNCTIONS[@]}"}; do [[ "$x" == "$3" || "$x" == "$2" ]] && return 0; done ;;
    T) for x in ${ONLY_TABLES[@]+"${ONLY_TABLES[@]}"}; do [[ "$x" == "$2" ]] && return 0; done ;;
    E|W|R|D) for x in ${ONLY_GRANTS[@]+"${ONLY_GRANTS[@]}"}; do [[ "$x" == "$2" ]] && return 0; done ;;
  esac
  return 1
}

COUNT=0; M_P=0; M_F=0; M_T=0; M_E=0; M_W=0; M_R=0; M_D=0
SPECS=()
: > "$RUN_DIR/work/worker-list"
: > "$RUN_DIR/work/worker-list-serial"
while IFS="$US" read -r kind label cmd sql expected; do
  [[ -z "$kind" ]] && continue
  keep_line "$kind" "$label" "$cmd" || continue
  COUNT=$((COUNT + 1))
  idx="$(printf '%03d' "$COUNT")"
  printf '%s\n' "$idx$US$kind$US$label$US$cmd$US$sql$US$expected" > "$RUN_DIR/work/$idx.spec"
  SPECS+=("$RUN_DIR/work/$idx.spec")
  # class R changes a CLUSTER-WIDE role attribute, so it must not overlap any other mutant: it gets its own serial phase.
  if [[ $kind == R ]]; then printf '%s\0' "$RUN_DIR/work/$idx.spec" >> "$RUN_DIR/work/worker-list-serial"
  else printf '%s\0' "$RUN_DIR/work/$idx.spec" >> "$RUN_DIR/work/worker-list"; fi
  eval "M_$kind=\$((M_$kind + 1))"
done < "$ALL"
[[ $COUNT -gt 0 ]] || { echo "nothing to mutate" >&2; exit 64; }

N_ALL=$((N_POL_ALL + N_FN_ALL + N_TB_ALL))
SCOPE_NOTE=""
[[ $FILTERED -eq 1 ]] && SCOPE_NOTE=" (filtered scope: $COUNT of $N_ALL mutants)"
echo "==> mutating: $M_P policies, $M_F functions, $M_T RLS tables, $((M_E + M_W + M_R + M_D)) grant/trigger mutants (E $M_E, W $M_W, R $M_R, D $M_D) (of $N_POL_ALL / $N_FN_ALL / $N_TB_ALL / $N_GR_ALL enumerated), $JOBS in parallel$SCOPE_NOTE"
run_parallel __worker "$RUN_DIR/work/worker-list"
if [[ -s "$RUN_DIR/work/worker-list-serial" ]]; then
  echo "==> class R (role attributes are cluster-wide): $M_R mutants, one at a time"
  JOBS_SAVED=$JOBS; JOBS=1
  run_parallel __worker "$RUN_DIR/work/worker-list-serial"
  JOBS=$JOBS_SAVED
  restore_roles
fi
drop_db "$TPL"   # the template is no longer needed

# ---- aggregate
: > "$RUN_DIR/survivors.txt"; : > "$RUN_DIR/killed.txt"; : > "$RUN_DIR/inert.txt"; : > "$RUN_DIR/errors.txt"
for st in KILLED SURVIVED INERT INFRA; do for kd in P F T E W R D; do eval "C_${st}_${kd}=0"; done; done
for spec in "${SPECS[@]}"; do
  idx="$(basename "$spec" .spec)"
  IFS=$US read -r _i kind label cmd _s _e < "$spec"
  case "$kind" in P) what="policy $label $cmd" ;; F) what="function $label" ;; T) what="rls-table $label" ;; E) what="grant-execute $label" ;; W) what="grant-table $label" ;; R) what="role-bypassrls $label" ;; D) what="drop-trigger $label" ;; esac
  res="$RUN_DIR/results/$idx.res"
  state=""; suite=""; line=""
  if [[ -f "$res" ]]; then IFS=$US read -r state _k _l _c suite line < "$res"; fi
  case "$state" in KILLED|SURVIVED|INERT) ;; *) state=INFRA ;; esac
  eval "C_${state}_${kind}=\$((C_${state}_${kind} + 1))"
  case "$state" in
    KILLED)   printf '%s | suite=%s | %s\n' "$what" "$suite" "$line" >> "$RUN_DIR/killed.txt" ;;
    SURVIVED) echo "$what" >> "$RUN_DIR/survivors.txt" ;;
    INERT)    printf '%s | %s\n' "$what" "$line" >> "$RUN_DIR/inert.txt" ;;
    INFRA)    printf '%s | %s\n' "$what" "${line:-no result recorded (worker crashed)}" >> "$RUN_DIR/errors.txt" ;;
  esac
done
sumk() { local s=0 k; for k in P F T E W R D; do s=$((s + $(eval "echo \$C_$1_$k"))); done; echo $s; }
N_KILLED=$(sumk KILLED); N_SURV=$(sumk SURVIVED); N_INERT=$(sumk INERT); N_ERR=$(sumk INFRA)
rm -rf "$RUN_DIR/work" "$RUN_DIR/results"
[[ -s "$RUN_DIR/errors.txt" ]] || rm -f "$RUN_DIR/errors.txt"

# Survivor ledger (--survivor-ledger): compare the survivor set with the committed ledger, both ways. A malformed ledger is a gate error.
: > "$RUN_DIR/ledger-diff.txt"
if [[ -n "$SURVIVOR_LEDGER" ]]; then
  perl -MJSON::PP -e '
    my ($lf, $sf) = @ARGV; my %L; my $d;
    { open my $fh, "<", $lf or die "cannot read the ledger $lf\n"; local $/; $d = eval { decode_json(<$fh>) }; die "the ledger is not valid JSON: $@" if $@; }
    my $e = $d->{survivors}; die "the ledger has no survivors array\n" unless ref $e eq "ARRAY";
    for my $x (@$e) {
      for my $k (qw(id reason owner date)) { die "ledger entry without a $k: " . encode_json($x) . "\n" unless defined $x->{$k} && length $x->{$k}; }
      die "ledger entry with a bad date (want YYYY-MM-DD): $x->{id}\n" unless $x->{date} =~ /^\d{4}-\d{2}-\d{2}$/;
      die "duplicate ledger id: $x->{id}\n" if $L{ $x->{id} }++;
    }
    my %S; open my $s, "<", $sf or die "cannot read $sf\n"; while (<$s>) { chomp; $S{$_} = 1 if length; }
    print "NEW SURVIVOR (not in the ledger): $_\n" for sort grep { !$L{$_} } keys %S;
    print "LISTED BUT NOT A SURVIVOR (killed now, or the mutant no longer exists; remove it from the ledger): $_\n" for sort grep { !$S{$_} } keys %L;
  ' "$SURVIVOR_LEDGER" "$RUN_DIR/survivors.txt" > "$RUN_DIR/ledger-diff.txt" || { echo "GATE ERROR: the survivor ledger $SURVIVOR_LEDGER is unusable" >&2; exit 3; }
fi

ELAPSED=$((SECONDS - START))
{
  echo "# Mutation gate $RUN_ID"
  echo
  echo "| | |"
  echo "|---|---|"
  echo "| git SHA | $SHA |"
  echo "| gate sha256 | $GATE_SHA256 |"
  echo "| working tree (db/, setup.sh, gate) | $([[ -z "$DIRTY" ]] && echo clean || echo "DIRTY: $(tr '\n' ';' <<< "$DIRTY")") |"
  echo "| postgres | $PGVER |"
  echo "| migration superuser | $MIGRATION_SU |"
  echo "| migrations | $MIGRATIONS_DIR |"
  echo "| wall-clock | ${ELAPSED}s |"
  echo "| suites (from $(basename "$SETUP_FILE")) | ${#SUITE_LIST[@]} |"
  echo "| control | $JOBS parallel copies, all green |"
  echo "| scope | $([[ $FILTERED -eq 1 ]] && echo "FILTERED$SCOPE_NOTE: policies [${ONLY_POLICIES[*]-}] functions [${ONLY_FUNCTIONS[*]-}] tables [${ONLY_TABLES[*]-}]" || echo "full") |"
  echo "| kill confirmation | $CONFIRM_RUNS rerun(s) on fresh clones, same assertion line each time |"
  echo
  echo "| | policies | functions | RLS tables | total |"
  echo "|---|---|---|---|---|"
  echo "| enumerated in public | $N_POL_ALL | $N_FN_ALL | $N_TB_ALL | $((N_POL_ALL + N_FN_ALL + N_TB_ALL)) |"
  echo "| mutated | $M_P | $M_F | $M_T | $((M_P + M_F + M_T)) |"
  echo "| killed | $C_KILLED_P | $C_KILLED_F | $C_KILLED_T | $N_KILLED |"
  echo "| survived | $C_SURVIVED_P | $C_SURVIVED_F | $C_SURVIVED_T | $N_SURV |"
  echo "| inert (control absent) | $C_INERT_P | $C_INERT_F | $C_INERT_T | $N_INERT |"
  echo "| infra / gate errors | $C_INFRA_P | $C_INFRA_F | $C_INFRA_T | $N_ERR |"
  echo
  echo "| grant-class mutants | E execute | W table write | R role bypassrls | D trigger drop |"
  echo "|---|---|---|---|---|"
  echo "| enumerated | $(awk -F '\t' 'NR>1 && $1=="E"' "$RUN_DIR/inventory-grants.tsv" | wc -l | tr -d ' ') | $(awk -F '\t' 'NR>1 && $1=="W"' "$RUN_DIR/inventory-grants.tsv" | wc -l | tr -d ' ') | $(awk -F '\t' 'NR>1 && $1=="R"' "$RUN_DIR/inventory-grants.tsv" | wc -l | tr -d ' ') | $(awk -F '\t' 'NR>1 && $1=="D"' "$RUN_DIR/inventory-grants.tsv" | wc -l | tr -d ' ') |"
  echo "| mutated | $M_E | $M_W | $M_R | $M_D |"
  echo "| killed | $C_KILLED_E | $C_KILLED_W | $C_KILLED_R | $C_KILLED_D |"
  echo "| survived | $C_SURVIVED_E | $C_SURVIVED_W | $C_SURVIVED_R | $C_SURVIVED_D |"
  echo "| inert | $C_INERT_E | $C_INERT_W | $C_INERT_R | $C_INERT_D |"
  echo "| infra | $C_INFRA_E | $C_INFRA_W | $C_INFRA_R | $C_INFRA_D |"
  echo
  echo "Database-level statements re-applied after each clone: $([[ -s "$DBGRANTS_FILE" ]] && echo "see dbgrants.sql" || echo "none found in migrations")."
  [[ -n "$DBG_WARN" ]] && echo "$DBG_WARN"
  echo "Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones."
  echo
  echo "Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; $CONFIRM_RUNS confirmation rerun(s) only make a false kill improbable (about p^$((CONFIRM_RUNS + 1)) for a flake that fires with probability p). Zero is not claimed."
  echo
  echo "Out of scope (not mutated): column grants, default privileges, role attributes other than BYPASSRLS, table grants to roles other than portico_app, views, check constraints. Function EXECUTE grants, portico_app table write grants, BYPASSRLS and triggers are the grant classes above."
  echo
  echo "## Survivors (a suite-green mutant: untested control)"; echo
  if [[ -s "$RUN_DIR/survivors.txt" ]]; then sed 's/^/- /' "$RUN_DIR/survivors.txt"; else echo "none"; fi
  echo; echo "## Inert (the mutation changed nothing: control absent, nothing to test)"; echo
  if [[ -s "$RUN_DIR/inert.txt" ]]; then sed 's/^/- /' "$RUN_DIR/inert.txt"; else echo "none"; fi
  if [[ -s "$RUN_DIR/errors.txt" ]]; then echo; echo "## Infra / gate errors (never counted as killed)"; echo; sed 's/^/- /' "$RUN_DIR/errors.txt"; fi
} > "$RUN_DIR/SUMMARY.md"

echo
echo "==> $COUNT mutants$SCOPE_NOTE: $N_KILLED killed, $N_SURV survived, $N_INERT inert, $N_ERR infra, ${ELAPSED}s"
echo "    artifacts: $RUN_DIR"
if [[ $N_ERR -gt 0 ]]; then echo "INFRA / GATE ERRORS (not counted as killed):" >&2; sed 's/^/  /' "$RUN_DIR/errors.txt" >&2; fi
if [[ $N_INERT -gt 0 ]]; then echo "INERT ($N_INERT): the mutation changed nothing (control absent); not a pass:" >&2; sed 's/^/  /' "$RUN_DIR/inert.txt" >&2; fi
[[ $N_ERR -gt 0 ]] && exit 3

if [[ -n "$SURVIVOR_LEDGER" ]]; then
  # Ledger mode: the survivor set must EQUAL the committed ledger, both ways. Inert and infra are never ledgered: they fail above.
  if [[ $N_SURV -gt 0 ]]; then echo "SURVIVORS ($N_SURV), compared with $(basename "$SURVIVOR_LEDGER"):" >&2; sed 's/^/  /' "$RUN_DIR/survivors.txt" >&2; fi
  [[ $N_INERT -gt 0 ]] && exit 1
  if [[ -s "$RUN_DIR/ledger-diff.txt" ]]; then
    echo "::error::the survivor set does not equal the ledger; every difference fails" >&2
    sed 's/^/  /' "$RUN_DIR/ledger-diff.txt" >&2
    exit 1
  fi
  echo "The survivor set equals the ledger exactly: $N_SURV accepted survivor(s), $N_KILLED killed, 0 inert, 0 infra$SCOPE_NOTE."
  exit 0
fi

if [[ $N_SURV -gt 0 ]]; then echo "SURVIVORS ($N_SURV): no suite noticed these mutations:" >&2; sed 's/^/  /' "$RUN_DIR/survivors.txt" >&2; fi
[[ $N_SURV -gt 0 || $N_INERT -gt 0 ]] && exit 1
echo "All mutants killed$SCOPE_NOTE."
exit 0
