#!/usr/bin/env bash
# Proves db/rollback/013_down.sql puts the database back to exactly what it was before 013 (012 stays), and that 013 can be re-applied.
# A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_013_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   0. db/rollback/990_before_013.sql IS the current 990 minus its eleven portico_scanner export pin lines (a mechanical diff, so the two cannot drift apart);
#   1. migrate everything BEFORE 013 (001-012: the check skips every file after 012, so 013 and 990 are the ones under test), apply db/rollback/990_before_013.sql, and
#      snapshot every fact 013 changes: the definer's and the scanner's privileges on export_job (table and column level), the policies on export_job, the export
#      functions, and role_execute_pin;
#   2. apply 013 and the CURRENT 990 TWICE and run export_worker_013_test green (control, and "migrate twice stays green"); the snapshot must have changed;
#   3. run 013_down twice (idempotent), and look at the pin rows BEFORE 990_before_013 re-runs (it rebuilds the whole pin table and would hide a down file that forgot them);
#      then 990_before_013 twice, as the rollback chain does;
#   4. the snapshot taken again must be IDENTICAL: 012's definer grants are back byte for byte, no worker function, no definer policy on export_job, and the guard's
#      own question has a clean answer (every pinned signature exists, portico_scanner's EXECUTE set equals its pin);
#   5. re-apply 013 and 990: the suite is green again with the same pass count.
# ROLLBACK_FILE_013 overrides 013_down.sql; it exists only to prove this check goes red against a deficient rollback.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_013_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/export_worker_013_test.sql
SNAP="$(mktemp -d)"
fail() { echo "ROLLBACK 013 CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }
snapshot() {
  psql -X -At -d "$DBN" <<'SQL'
select 'tbl|' || r || '|' || coalesce((select string_agg(privilege_type, ',' order by privilege_type)
                                       from information_schema.role_table_grants g where g.grantee = r and g.table_name = 'export_job'), '')
from unnest(array['portico_app', 'portico_definer', 'portico_scanner', 'portico_auth']) r
union all
select 'col|' || grantee || '|' || string_agg(column_name || ':' || privilege_type, ',' order by column_name, privilege_type)
from information_schema.column_privileges
where table_name = 'export_job' and grantee in ('portico_app', 'portico_definer', 'portico_scanner', 'portico_auth')
group by grantee
union all
select 'pol|' || policyname || '|' || cmd || '|' || permissive || '|' || array_to_string(roles, ',') || '|' || coalesce(qual, '') || '|' || coalesce(with_check, '')
from pg_policies where tablename = 'export_job' and schemaname = 'public'
union all
select 'column|' || column_name || '|' || data_type || '|' || is_nullable || '|' || coalesce(column_default, '') from information_schema.columns where table_schema = 'public' and table_name = 'export_job'
union all
select 'idx|' || indexname || '|' || indexdef from pg_indexes where schemaname = 'public' and tablename in ('business', 'submission', 'export_job')
union all
select 'con|' || conname || '|' || pg_get_constraintdef(oid) from pg_constraint where conrelid = 'export_job'::regclass
union all
select 'fn|' || p.oid::regprocedure::text || '|owner=' || pg_get_userbyid(p.proowner) || '|scanner=' || has_function_privilege('portico_scanner', p.oid, 'execute')
       || '|app=' || has_function_privilege('portico_app', p.oid, 'execute')
from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.proname like 'export\_%'
union all
select 'pin|' || role_name || '|' || signature from role_execute_pin
order by 1;
SQL
}
suite_passes() {
  local out
  out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "$1: suite not green: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
  grep -c 'NOTICE:  pass  ' <<< "$out"
}

# 0. 990_before_013 IS the current 990 minus the eleven scanner export pin lines
diff <(grep -v "^    \['portico_scanner', 'export_" db/migrations/990_role_grants.sql) <(sed '1,3d' db/rollback/990_before_013.sql) > "$SNAP/990diff.txt" \
  || fail "db/rollback/990_before_013.sql is not the current 990 minus the eleven export worker and retention pin lines: $(head -6 "$SNAP/990diff.txt" | tr '\n' ' ')"

# 1. before 013
for f in db/migrations/*.sql; do
  [[ "$(basename "$f" | cut -c1-3)" > "012" ]] && continue
  quiet -f "$f"
done
quiet -f db/rollback/990_before_013.sql
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 013 is empty"
grep -q '^pin|portico_app|export_request' "$SNAP/before.txt" || fail "the snapshot before 013 lacks 012's pin rows (990_before_013 did not run?)"
! grep -q 'export_claim\|export_complete\|definer_select\|definer_update' "$SNAP/before.txt" || fail "the pre-013 snapshot already mentions an object 013 adds"

# 2. 013 and the current 990, TWICE, and the suite green
for round in 1 2; do
  for f in db/migrations/013_*.sql db/migrations/990_*.sql; do quiet -f "$f"; done
done
before="$(suite_passes 'after applying 013 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 013 was applied (the check proves nothing)"

# 3. down, twice, then the previous 990 (twice)
down="${ROLLBACK_FILE_013:-db/rollback/013_down.sql}"
quiet -f "$down" || fail "$down failed"
quiet -f "$down" || fail "$down is not idempotent"
left="$(q "select coalesce(string_agg('pin|' || role_name || '|' || signature, ' ' order by signature), '') from role_execute_pin where role_name = 'portico_scanner' and signature like 'export\_%'")"
[[ -z "$left" ]] || fail "the database after the rollback is not the database before 013: the down file left its pin rows behind: $left"
quiet -f db/rollback/990_before_013.sql || fail "990_before_013.sql does not apply after the down"
quiet -f db/rollback/990_before_013.sql || fail "990_before_013.sql is not idempotent"

# 4. identical to the state before 013, and the guard's question is clean
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 013: $(head -14 "$SNAP/diff.txt" | tr '\n' ' ')"
[[ "$(q "select count(*) from role_execute_pin where to_regprocedure(signature) is null")" == 0 ]] \
  || fail "the pin names a function that does not exist after the rollback (the guard would refuse to start)"
[[ "$(q "select (select array_agg(p.oid::regprocedure::text order by p.oid::regprocedure::text) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_scanner', p.oid, 'execute')) is not distinct from (select array_agg(signature order by signature) from role_execute_pin where role_name = 'portico_scanner')")" == t ]] \
  || fail "portico_scanner's EXECUTE set is not its pin after the rollback"

# 5. reversible
quiet -f db/migrations/013_export_worker.sql
quiet -f db/migrations/990_role_grants.sql
after="$(suite_passes 'after re-applying 013 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

echo "rollback_013: down is idempotent and restores the pre-013 state exactly (012's definer grants, no worker function, no definer policy on export_job, the old pin rows); 013 re-applies ($after passes)"
