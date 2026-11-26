#!/usr/bin/env bash
# Portico policy mutation gate.
#
# A security control that can be neutered without any test noticing is an untested control.
# This script makes that a machine check: it neuters every RLS policy and every
# SECURITY DEFINER function in schema public, one at a time, on its own database, and runs
# every registered suite against the mutant. A mutant that no suite kills is a SURVIVOR.
#
# Usage:
#   db/tests/mutation_gate.sh [--only-policy <table>.<name>]... [--only-function <name>]...
#                             [--jobs N] [--setup-file PATH] [--migrations-dir DIR]
#                             [--out-root DIR]
#
# Connection comes from the standard PG* env vars (PGHOST, PGPORT, PGUSER, PGPASSWORD). The
# connecting role must be a superuser (it builds databases and is "the migration superuser").
# GATE_ADMIN_DB (default postgres) is the maintenance database used for create/drop database.
#
# Flow
#   1. Build ONE template database from db/migrations/*.sql (ON_ERROR_STOP, in order), then
#      enumerate public policies (pg_policies) and SECURITY DEFINER functions (pg_proc.prosecdef).
#   2. CONTROL FIRST: run every registered suite on an unmutated clone. Not fully green =>
#      exit 2 "CONTROL FAILED" (otherwise every mutant would look "caught").
#   3. One mutant per policy: alter policy ... using (true) / with check (true) (by cmd:
#      SELECT/DELETE using; INSERT with check; UPDATE/ALL both). Name, cmd, roles and
#      permissive/restrictive are untouched; this is verified after the alter.
#   4. One mutant per SECURITY DEFINER function: owner to the migration superuser and
#      search_path = public. Where the function already is so, this is a no-op and the mutant
#      SURVIVES; that is the honest result.
#   5. Each suite runs on its OWN fresh clone of the (mutated) database. KILLED when at least
#      one suite fails (psql exit non-zero, or pass count != expected count).
#
# Suites: read from the SUITES array in setup.sh (name|file|expected|extra-seed), the single
# source of truth. --setup-file points at another copy (used to prove the control check).
# Suite files resolve to db/tests/<file>; extra seeds resolve from the repository root.
#
# Database-level state is NOT copied by "create database ... template". After every clone this
# script re-applies each database-level statement the migrations make: revoke/grant ... on
# database <db>, and alter database <db> ... (found by scanning the migrations with comments
# stripped; the database name is rewritten to the clone). The list is written to
# <run>/dbgrants.sql and echoed in control.log. If a migration changes database-level state
# inside a DO block (e.g. via current_database()) the scan cannot see it; the script warns.
#
# Scope filter (so later slices gate only what they touch): when any --only-* flag is given,
# only the listed policies/functions are mutated (a kind with no flag is skipped).
# --only-function matches the function name or its full regprocedure signature.
#
# Output: <out-root>/<UTC timestamp>-<short sha>/ (default out-root artifacts/mutation):
#   survivors.txt killed.txt errors.txt control.log SUMMARY.md mutants/<n>-<label>.log
#   inventory-policies.tsv inventory-functions.tsv dbgrants.sql template-build.log
#
# Exit codes: 0 every mutant killed; 1 at least one survivor; 2 CONTROL FAILED;
#             3 gate error (template build, infrastructure failure on a mutant, no result);
#             64 usage error.
#
# Every database this script creates is named ${PREFIX}_* and is dropped by the script itself
# (drop database ... with (force)), per mutant as it finishes and again on exit.

set -uo pipefail

US=$'\x1f'   # field separator for spec/result lines; non-whitespace so empty fields survive `read`
SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
ROOT="$(cd "$(dirname "$SELF")/../.." && pwd)"
ADMIN_DB="${GATE_ADMIN_DB:-postgres}"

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
    sleep 1
  done
  return 1
}

load_suites() {        # <setup-file>: fill SUITE_LIST from the SUITES array; do not source setup.sh
  SUITE_LIST=()
  local line
  while IFS= read -r line; do SUITE_LIST+=("$line"); done < <(
    awk '/^SUITES=\(/{f=1;next} f&&/^\)/{f=0} f' "$1" | sed -n 's/^[[:space:]]*"\(.*\)"[[:space:]]*$/\1/p')
  [[ ${#SUITE_LIST[@]} -gt 0 ]]
}

first_failure() {      # stdin: psql output -> first FAIL/ERROR line (pass notices excluded)
  grep -E 'FAIL|ERROR' | grep -v 'NOTICE:  pass  ' | head -1 | sed -e 's/^[[:space:]]*//' -e 's#^psql:[^:]*/#psql:#'
}

# run_file <db> <file>: sets RF_OUT, RF_STATUS. psql exit 2 = connection problem: retried once.
run_file() {
  local attempt
  for attempt in 1 2; do
    RF_OUT="$(psql -X -v ON_ERROR_STOP=1 -d "$1" -f "$2" 2>&1)"; RF_STATUS=$?
    [[ $RF_STATUS -ne 2 ]] && return 0
    sleep 1
  done
}

# run_suite <source-db> <tag> <suite-entry> <log>
# Clones <source-db> to a fresh database, loads the extra seed, runs the suite, drops the clone.
# Sets SR_STATE (ok|fail|infra), SR_NAME, SR_DETAIL (first failure line / reason), SR_COUNT.
run_suite() {
  local src=$1 tag=$2 entry=$3 log=$4 name file expected extra db passes
  IFS='|' read -r name file expected extra <<< "$entry"
  SR_NAME=$name; SR_STATE=infra; SR_DETAIL=""; SR_COUNT=0
  db="${PREFIX}_${tag}_${name}"
  if ! clone_db "$src" "$db" >>"$log" 2>&1; then
    SR_DETAIL="could not clone $src to $db"; drop_db "$db"; return 0
  fi
  if [[ -n "$extra" ]]; then
    run_file "$db" "$ROOT/$extra"
    if [[ $RF_STATUS -ne 0 ]]; then
      { echo "---- suite $name: extra seed $extra FAILED (psql exit $RF_STATUS)"; echo "$RF_OUT"; } >>"$log"
      SR_STATE=fail; SR_DETAIL="extra seed $extra failed: $(first_failure <<< "$RF_OUT")"
      [[ $RF_STATUS -eq 2 ]] && { SR_STATE=infra; SR_DETAIL="connection failure loading extra seed"; }
      drop_db "$db"; return 0
    fi
  fi
  run_file "$db" "$TESTS_DIR/$file"
  passes="$(grep -c 'NOTICE:  pass  ' <<< "$RF_OUT" || true)"
  SR_COUNT=$passes
  if [[ $RF_STATUS -eq 2 ]]; then
    SR_STATE=infra; SR_DETAIL="psql connection failure (exit 2)"
  elif [[ $RF_STATUS -eq 0 && $passes -eq $expected ]]; then
    SR_STATE=ok
  else
    SR_STATE=fail
    SR_DETAIL="$(first_failure <<< "$RF_OUT")"
    if [[ -z "$SR_DETAIL" ]]; then
      if [[ $RF_STATUS -ne 0 ]]; then SR_DETAIL="psql exit $RF_STATUS"
      else SR_DETAIL="pass count $passes != expected $expected"; fi
    fi
  fi
  { echo "---- suite $name: $SR_STATE, passes $passes/$expected, psql exit $RF_STATUS"; echo "$RF_OUT"; } >>"$log"
  drop_db "$db"
}

# ---------------------------------------------------------------- worker (one mutant)

worker() {
  local spec=$1 idx kind label cmd sql expected safe log M pre post t p suite_entry
  IFS=$US read -r idx kind label cmd sql expected < "$spec"
  safe="$(tr -c 'A-Za-z0-9_.-' '_' <<< "$label")"
  log="$RUN_DIR/mutants/${idx}-${safe}.log"
  M="${PREFIX}_m${idx}"
  local res="$RUN_DIR/results/${idx}.res"
  finish() { printf '%s\n' "$1$US$kind$US$label$US$cmd$US$2$US$3" > "$res"; drop_db "$M"; }

  { echo "mutant $idx  kind=$kind  target=$label  cmd/name=$cmd"; echo "mutation: $sql"; } > "$log"
  if ! clone_db "$TPL" "$M" >>"$log" 2>&1; then
    echo "INFRA: could not clone template" >>"$log"; finish INFRA "" "could not clone template"; return 0
  fi

  # state before, mutation, state after (fidelity check: the mutation did what it claims)
  if [[ $kind == P ]]; then
    t="${label%%.*}"; p="${label#*.}"
    local stq="select format('%s|%s|%s|%s|%s', cmd, roles, permissive, coalesce(qual,''), coalesce(with_check,'')) from pg_policies where schemaname='public' and tablename=:'t' and policyname=:'p'"
    pre="$(q -d "$M" -v t="$t" -v p="$p" <<< "$stq")"
    if ! q -d "$M" -c "$sql" >>"$log" 2>&1; then
      echo "INFRA: mutation failed to apply" >>"$log"; finish INFRA "" "mutation failed to apply"; return 0
    fi
    post="$(q -d "$M" -v t="$t" -v p="$p" <<< "$stq")"
    if [[ "$post" != "$expected" ]]; then
      echo "INFRA: post-mutation state '$post' != expected '$expected'" >>"$log"
      finish INFRA "" "post-mutation policy state '$post' != expected '$expected'"; return 0
    fi
  else
    local stq="select coalesce(pg_get_userbyid(proowner),'?') || '|' || coalesce(proconfig::text,'') from pg_proc where oid = to_regprocedure(:'sig')"
    pre="$(q -d "$M" -v sig="$label" <<< "$stq")"
    if ! q -d "$M" -c "$sql" >>"$log" 2>&1; then
      echo "INFRA: mutation failed to apply" >>"$log"; finish INFRA "" "mutation failed to apply"; return 0
    fi
    post="$(q -d "$M" -v sig="$label" <<< "$stq")"
    if [[ "$post" != "$expected" ]]; then
      echo "INFRA: post-mutation state '$post' != expected '$expected'" >>"$log"
      finish INFRA "" "post-mutation function state '$post' != expected '$expected'"; return 0
    fi
  fi
  if [[ "$pre" == "$post" ]]; then echo "NOTE: mutation is a NO-OP on this schema (state before == after: $pre)" >>"$log"
  else echo "state before: $pre"$'\n'"state after:  $post" >>"$log"; fi

  # every suite on its own fresh clone of the mutated database
  local first_suite="" first_line="" infra=""
  for suite_entry in "${SUITE_LIST[@]}"; do
    run_suite "$M" "m${idx}" "$suite_entry" "$log"
    case "$SR_STATE" in
      fail)  [[ -z "$first_suite" ]] && { first_suite="$SR_NAME"; first_line="$SR_DETAIL"; } ;;
      infra) infra="$SR_NAME: $SR_DETAIL" ;;
    esac
  done
  if [[ -n "$first_suite" ]]; then
    echo "RESULT: KILLED by suite $first_suite: $first_line" >>"$log"; finish KILLED "$first_suite" "$first_line"
  elif [[ -n "$infra" ]]; then
    echo "RESULT: INFRA $infra" >>"$log"; finish INFRA "" "$infra"
  else
    echo "RESULT: SURVIVED (all ${#SUITE_LIST[@]} suites green on the mutant)" >>"$log"; finish SURVIVED "" ""
  fi
}

if [[ "${1:-}" == "__worker" ]]; then
  load_suites "$SETUP_FILE" || exit 3
  worker "$2"; exit 0
fi

# ---------------------------------------------------------------- main

ONLY_POLICIES=(); ONLY_FUNCTIONS=()
JOBS=8
SETUP_FILE="$ROOT/setup.sh"
MIGRATIONS_DIR="$ROOT/db/migrations"
OUT_ROOT="$ROOT/artifacts/mutation"
usage() { sed -n '2,20p' "$SELF" | sed 's/^# \{0,1\}//'; }
while [[ $# -gt 0 ]]; do
  case "$1" in
    --only-policy)   [[ $# -ge 2 ]] || { usage >&2; exit 64; }; ONLY_POLICIES+=("$2"); shift 2 ;;
    --only-function) [[ $# -ge 2 ]] || { usage >&2; exit 64; }; ONLY_FUNCTIONS+=("$2"); shift 2 ;;
    --jobs)          JOBS="$2"; shift 2 ;;
    --setup-file)    SETUP_FILE="$2"; shift 2 ;;
    --migrations-dir) MIGRATIONS_DIR="$2"; shift 2 ;;
    --out-root)      OUT_ROOT="$2"; shift 2 ;;
    -h|--help)       usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage >&2; exit 64 ;;
  esac
done
[[ "$JOBS" =~ ^[0-9]+$ && "$JOBS" -ge 1 ]] || { echo "--jobs must be a positive integer" >&2; exit 64; }
[[ -f "$SETUP_FILE" ]] || { echo "setup file not found: $SETUP_FILE" >&2; exit 64; }
[[ -d "$MIGRATIONS_DIR" ]] || { echo "migrations dir not found: $MIGRATIONS_DIR" >&2; exit 64; }
TESTS_DIR="$ROOT/db/tests"
FILTERED=0
if [[ ${#ONLY_POLICIES[@]} -gt 0 || ${#ONLY_FUNCTIONS[@]} -gt 0 ]]; then FILTERED=1; fi

START=$SECONDS
SHA="$(git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo nogit)"
DIRTY=""
git -C "$ROOT" diff --quiet HEAD -- db setup.sh 2>/dev/null || DIRTY=" (working tree has uncommitted changes under db/ or setup.sh)"
RUN_ID="$(date -u +%Y%m%dT%H%M%SZ)-$SHA"
RUN_DIR="$OUT_ROOT/$RUN_ID"
mkdir -p "$RUN_DIR/mutants" "$RUN_DIR/results" "$RUN_DIR/work"
RUN_DIR="$(cd "$RUN_DIR" && pwd)"
PREFIX="mg_$(date -u +%s)_$$"
TPL="${PREFIX}_tpl"
DBGRANTS_FILE="$RUN_DIR/dbgrants.sql"
export US ROOT ADMIN_DB RUN_DIR PREFIX TPL SETUP_FILE TESTS_DIR DBGRANTS_FILE

cleanup() {
  local rc=$? d
  for d in $(q -d "$ADMIN_DB" -c "select datname from pg_database where datname like '${PREFIX}\\_%'" 2>/dev/null); do
    drop_db "$d"
  done
  exit $rc
}
trap cleanup EXIT
trap 'exit 130' INT TERM

echo "==> mutation gate $RUN_ID (jobs=$JOBS)"
load_suites "$SETUP_FILE" || { echo "no SUITES entries found in $SETUP_FILE" >&2; exit 3; }
echo "    suites from $SETUP_FILE: ${#SUITE_LIST[@]}"
for s in "${SUITE_LIST[@]}"; do echo "      $s"; done
for s in "${SUITE_LIST[@]}"; do
  IFS='|' read -r n f e x <<< "$s"
  [[ -f "$TESTS_DIR/$f" ]] || { echo "suite file missing: $TESTS_DIR/$f" >&2; exit 3; }
  [[ -z "$x" || -f "$ROOT/$x" ]] || { echo "extra seed missing: $ROOT/$x" >&2; exit 3; }
done
if ! q -d "$ADMIN_DB" -c "select 1" >/dev/null 2>&1; then echo "cannot connect to postgres (PG* env)" >&2; exit 3; fi
[[ "$(q -d "$ADMIN_DB" -c "select rolsuper from pg_roles where rolname = current_user")" == t ]] \
  || { echo "connecting role must be a superuser" >&2; exit 3; }
PGVER="$(q -d "$ADMIN_DB" -c "select version()")"
MIGRATION_SU="$(q -d "$ADMIN_DB" -c "select current_user")"

# ---- database-level state the migrations make (not inherited by template clones)
perl -0777 -ne '
  s/--[^\n]*//g;
  while (/((?:revoke|grant)\b[^;]*?\bon\s+database\s+[^\s;]+[^;]*;|alter\s+database\s+[^\s;]+[^;]*;)/gis) {
    my $s = $1;
    $s =~ s/(\bon\s+database\s+)[^\s;]+/$1"__DB__"/is;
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
N_POL_ALL=$(( $(wc -l < "$RUN_DIR/inventory-policies.tsv") - 1 ))
N_FN_ALL=$(( $(wc -l < "$RUN_DIR/inventory-functions.tsv") - 1 ))
echo "    enumerated $N_POL_ALL policies and $N_FN_ALL SECURITY DEFINER functions in public"

# ---- CONTROL FIRST
echo "==> control: every suite on an unmutated clone of the template"
CONTROL_LOG="$RUN_DIR/control.log"
{
  echo "control run $RUN_ID  postgres: $PGVER"
  echo "database-level statements re-applied after every clone (from $MIGRATIONS_DIR):"
  if [[ -s "$DBGRANTS_FILE" ]]; then sed 's/^/  /' "$DBGRANTS_FILE"; else echo "  none (no 'on database' grant/revoke and no 'alter database' in the migrations)"; fi
  [[ -n "$DBG_WARN" ]] && echo "  $DBG_WARN"
  echo
} > "$CONTROL_LOG"
CONTROL_OK=1
CONTROL_FAILS=()
for s in "${SUITE_LIST[@]}"; do
  run_suite "$TPL" "ctl" "$s" "$CONTROL_LOG"
  IFS='|' read -r n f e x <<< "$s"
  printf '    %-18s %s/%s  %s\n' "$n" "$SR_COUNT" "$e" "$SR_STATE"
  if [[ "$SR_STATE" != ok ]]; then CONTROL_OK=0; CONTROL_FAILS+=("$n: $SR_DETAIL"); fi
done
if [[ $CONTROL_OK -ne 1 ]]; then
  {
    echo "# Mutation gate $RUN_ID"; echo
    echo "**CONTROL FAILED** on the unmutated schema. No mutant was run. See control.log."; echo
    for c in "${CONTROL_FAILS[@]}"; do echo "- $c"; done
  } > "$RUN_DIR/SUMMARY.md"
  echo "CONTROL FAILED: the unmutated database is not green, so no mutant result would mean anything." >&2
  for c in "${CONTROL_FAILS[@]}"; do echo "  $c" >&2; done
  echo "---- control.log (failing output) ----" >&2
  grep -E 'suite .*: (fail|infra)|FAIL|ERROR' "$CONTROL_LOG" | grep -v 'NOTICE:  pass  ' >&2
  echo "full log: $CONTROL_LOG" >&2
  exit 2
fi
echo "    control GREEN: all ${#SUITE_LIST[@]} suites at their expected counts"

# ---- build mutant specs
ALL="$RUN_DIR/work/all-mutants.txt"
q -d "$TPL" -F "$US" -c "
  select 'P', format('%s.%s', tablename, policyname), cmd,
    format('alter policy %I on %I.%I%s', policyname, schemaname, tablename,
      case when cmd in ('SELECT','DELETE') then ' using (true)'
           when cmd = 'INSERT' then ' with check (true)'
           else ' using (true) with check (true)' end),
    format('%s|%s|%s|%s|%s', cmd, roles::text,
      case when permissive = 'PERMISSIVE' then 'PERMISSIVE' else 'RESTRICTIVE' end,
      case when cmd = 'INSERT' then '' else 'true' end,
      case when cmd in ('SELECT','DELETE') then '' else 'true' end)
  from pg_policies where schemaname = 'public'
  union all
  select 'F', p.oid::regprocedure::text, p.proname,
    format('alter function %s owner to %I; alter function %s set search_path = public',
           p.oid::regprocedure, current_user, p.oid::regprocedure),
    format('%s|{search_path=public}', current_user)
  from pg_proc p join pg_namespace n on n.oid = p.pronamespace
  where n.nspname = 'public' and p.prosecdef
  order by 1 desc, 2" > "$ALL"
# (order by 1 desc: policies first, then functions)

keep_line() {   # <kind> <label> <name-field>
  local x
  if [[ $FILTERED -eq 0 ]]; then return 0; fi
  if [[ $1 == P ]]; then
    for x in ${ONLY_POLICIES[@]+"${ONLY_POLICIES[@]}"}; do [[ "$x" == "$2" ]] && return 0; done
  else
    for x in ${ONLY_FUNCTIONS[@]+"${ONLY_FUNCTIONS[@]}"}; do [[ "$x" == "$3" || "$x" == "$2" ]] && return 0; done
  fi
  return 1
}

COUNT=0; N_POL=0; N_FN=0
SPECS=()
while IFS="$US" read -r kind label cmd sql expected; do
  [[ -z "$kind" ]] && continue
  keep_line "$kind" "$label" "$cmd" || continue
  COUNT=$((COUNT + 1))
  idx="$(printf '%03d' "$COUNT")"
  printf '%s\n' "$idx$US$kind$US$label$US$cmd$US$sql$US$expected" > "$RUN_DIR/work/$idx.spec"
  SPECS+=("$RUN_DIR/work/$idx.spec")
  if [[ $kind == P ]]; then N_POL=$((N_POL + 1)); else N_FN=$((N_FN + 1)); fi
done < "$ALL"
for x in ${ONLY_POLICIES[@]+"${ONLY_POLICIES[@]}"}; do
  grep -q "^P$US$x$US" "$ALL" || { echo "--only-policy $x matches no public policy (expected <table>.<name>)" >&2; exit 64; }
done
for x in ${ONLY_FUNCTIONS[@]+"${ONLY_FUNCTIONS[@]}"}; do
  awk -F "$US" -v x="$x" '$1=="F" && ($3==x || $2==x){f=1} END{exit !f}' "$ALL" \
    || { echo "--only-function $x matches no SECURITY DEFINER function in public" >&2; exit 64; }
done
[[ $COUNT -gt 0 ]] || { echo "nothing to mutate" >&2; exit 64; }

echo "==> mutating: $N_POL policies, $N_FN functions (of $N_POL_ALL / $N_FN_ALL enumerated), $JOBS in parallel"
printf '%s\0' "${SPECS[@]}" | xargs -0 -n1 -P "$JOBS" "$SELF" __worker
# the template is no longer needed
drop_db "$TPL"

# ---- aggregate
: > "$RUN_DIR/survivors.txt"; : > "$RUN_DIR/killed.txt"; : > "$RUN_DIR/errors.txt"
N_KILLED=0; N_SURV=0; N_ERR=0; K_POL=0; K_FN=0; S_POL=0; S_FN=0
for spec in "${SPECS[@]}"; do
  idx="$(basename "$spec" .spec)"
  IFS=$US read -r _i kind label cmd _s _e < "$spec"
  if [[ $kind == P ]]; then what="policy $label $cmd"; else what="function $label"; fi
  res="$RUN_DIR/results/$idx.res"
  state=""; suite=""; line=""
  if [[ -f "$res" ]]; then IFS=$US read -r state _k _l _c suite line < "$res"; fi
  case "$state" in
    KILLED)   N_KILLED=$((N_KILLED + 1)); [[ $kind == P ]] && K_POL=$((K_POL + 1)) || K_FN=$((K_FN + 1))
              printf '%s | suite=%s | %s\n' "$what" "$suite" "$line" >> "$RUN_DIR/killed.txt" ;;
    SURVIVED) N_SURV=$((N_SURV + 1)); [[ $kind == P ]] && S_POL=$((S_POL + 1)) || S_FN=$((S_FN + 1))
              echo "$what" >> "$RUN_DIR/survivors.txt" ;;
    *)        N_ERR=$((N_ERR + 1)); printf '%s | %s\n' "$what" "${line:-no result recorded (worker crashed)}" >> "$RUN_DIR/errors.txt" ;;
  esac
done
rm -rf "$RUN_DIR/work" "$RUN_DIR/results"
[[ -s "$RUN_DIR/errors.txt" ]] || rm -f "$RUN_DIR/errors.txt"

ELAPSED=$((SECONDS - START))
{
  echo "# Mutation gate $RUN_ID"
  echo
  echo "| | |"
  echo "|---|---|"
  echo "| git SHA | $SHA$DIRTY |"
  echo "| postgres | $PGVER |"
  echo "| migration superuser | $MIGRATION_SU |"
  echo "| wall-clock | ${ELAPSED}s |"
  echo "| suites (from $(basename "$SETUP_FILE")) | ${#SUITE_LIST[@]} |"
  echo "| scope | $([[ $FILTERED -eq 1 ]] && echo "filtered: policies [${ONLY_POLICIES[*]-}] functions [${ONLY_FUNCTIONS[*]-}]" || echo "full") |"
  echo "| policies in public (enumerated / mutated) | $N_POL_ALL / $N_POL |"
  echo "| security definer functions in public (enumerated / mutated) | $N_FN_ALL / $N_FN |"
  echo "| mutants run | $COUNT |"
  echo "| killed | $N_KILLED (policies $K_POL, functions $K_FN) |"
  echo "| survived | $N_SURV (policies $S_POL, functions $S_FN) |"
  echo "| gate errors | $N_ERR |"
  echo
  echo "Control: every suite green on an unmutated clone (see control.log)."
  echo "Database-level statements re-applied after each clone: $([[ -s "$DBGRANTS_FILE" ]] && echo "see dbgrants.sql" || echo "none found in migrations")."
  [[ -n "$DBG_WARN" ]] && echo "$DBG_WARN"
  echo
  echo "## Survivors (untested controls)"
  echo
  if [[ -s "$RUN_DIR/survivors.txt" ]]; then sed 's/^/- /' "$RUN_DIR/survivors.txt"; else echo "none"; fi
  if [[ -s "$RUN_DIR/errors.txt" ]]; then echo; echo "## Gate errors (not counted as killed or survived)"; echo; sed 's/^/- /' "$RUN_DIR/errors.txt"; fi
} > "$RUN_DIR/SUMMARY.md"

echo
echo "==> $COUNT mutants: $N_KILLED killed, $N_SURV survived, $N_ERR gate errors, ${ELAPSED}s"
echo "    artifacts: $RUN_DIR"
if [[ $N_ERR -gt 0 ]]; then echo "GATE ERRORS (not counted as killed):" >&2; sed 's/^/  /' "$RUN_DIR/errors.txt" >&2; fi
if [[ $N_SURV -gt 0 ]]; then
  echo "SURVIVORS ($N_SURV): no suite noticed these mutations:" >&2
  sed 's/^/  /' "$RUN_DIR/survivors.txt" >&2
fi
[[ $N_ERR -gt 0 ]] && exit 3
[[ $N_SURV -gt 0 ]] && exit 1
echo "All mutants killed."
exit 0
