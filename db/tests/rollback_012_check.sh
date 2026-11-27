#!/usr/bin/env bash
# Proves db/rollback/012_down.sql puts the database back to exactly what it was before 012, and that 012 can be re-applied.
# A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_012_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   1. migrate everything BEFORE 012 (001-011: the check skips every file after 011, so 012 and 990 are the ones under test), apply db/rollback/990_before_012.sql (990 as it was before 012), and snapshot every
#      fact 012 changes: portico_app's and portico_definer's privileges on export_job (table and column level), export_job's columns,
#      constraints and indexes, the export functions, and the role_execute_pin rows;
#   2. apply 012 and the CURRENT 990 TWICE, and run export_job_test green (control, and "migrate twice stays green");
#   3. run 013_down (the chain's newest), 012_down twice (idempotent), then 990_before_012 (twice) as the rollback chain does;
#   4. the snapshot taken again must be IDENTICAL: the 002 grants are back, no export function, none of 012's columns, no index, no
#      check, and the pin rows are the old ones; and the guard's own question has a clean answer (every pinned signature exists, and
#      portico_app's EXECUTE set equals its pin);
#   5. re-apply 012 and 990: the one-shot legacy cleanup RUNS AGAIN (the down dropped its marker, so a row planted now is cleaned and the marker
#      is back), and the suite is green again with the same pass count.
# ROLLBACK_FILE_012 overrides 012_down.sql; it exists only to prove this check goes red against a deficient rollback
# (db/tests/rollback_012_deficient_check.sh).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_012_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/export_job_test.sql
SNAP="$(mktemp -d)"
fail() { echo "ROLLBACK 012 CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }

snapshot() {
  psql -X -At -d "$DBN" <<'SQL'
select 'tbl|' || r || '|' || coalesce((select string_agg(privilege_type, ',' order by privilege_type)
                                       from information_schema.role_table_grants g where g.grantee = r and g.table_name = 'export_job'), '')
from unnest(array['portico_app', 'portico_definer', 'portico_auth']) r
union all
select 'col|' || grantee || '|' || string_agg(column_name || ':' || privilege_type, ',' order by column_name, privilege_type)
from information_schema.column_privileges
where table_name = 'export_job' and grantee in ('portico_app', 'portico_definer', 'portico_auth')
group by grantee
union all
select 'column|' || column_name || '|' || data_type || '|' || is_nullable || '|' || coalesce(column_default, '')
from information_schema.columns where table_name = 'export_job' and table_schema = 'public'
union all
select 'constraint|' || conname || '|' || pg_get_constraintdef(oid) from pg_constraint where conrelid = 'export_job'::regclass
union all
select 'index|' || indexname || '|' || indexdef from pg_indexes where tablename = 'export_job' and schemaname = 'public'
union all
select 'fn|' || p.oid::regprocedure::text from pg_proc p join pg_namespace n on n.oid = p.pronamespace
where n.nspname = 'public' and p.proname like 'export\_%'
union all
select 'pin|' || role_name || '|' || signature from role_execute_pin
order by 1;
SQL
}

suite_passes() {
  local out
  out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "$1: the suite is not green: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
  grep -c 'NOTICE:  pass  ' <<< "$out"
}

# 0. db/rollback/990_before_012.sql IS the current 990 minus its two export pin lines (a mechanical diff, so the two cannot drift apart)
diff <(grep -v "^    \['portico_[a-z]*', *'export_" db/migrations/990_role_grants.sql) <(sed '1,3d' db/rollback/990_before_012.sql) > "$SNAP/990diff.txt" \
  || fail "db/rollback/990_before_012.sql is not the current 990 minus the export pin lines (012's two and 013's seven): $(head -6 "$SNAP/990diff.txt" | tr '\n' ' ')"

# 1. before 012
for f in db/migrations/*.sql; do
  [[ "$(basename "$f" | cut -c1-3)" > "011" ]] && continue
  quiet -f "$f"
done
quiet -f db/rollback/990_before_012.sql
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 012 is empty"
grep -q '^pin|' "$SNAP/before.txt" || fail "the snapshot before 012 has no pin rows (990_before_012 did not run?)"
! grep -q 'export_request\|export_download_open\|export_job_one_open\|export_job_tenant_created\|failure_code' "$SNAP/before.txt" || fail "the pre-012 snapshot already mentions an object 012 adds"

# 2. 012 and the current 990, TWICE, and the suite green
for round in 1 2; do
  for f in db/migrations/012_*.sql db/migrations/013_*.sql db/migrations/990_*.sql; do quiet -f "$f"; done
done
before="$(suite_passes 'after applying 012 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 012 was applied (the check proves nothing)"

# 3. down, twice, then the previous 990 (twice), as the rollback chain does
down="${ROLLBACK_FILE_012:-db/rollback/012_down.sql}"
quiet -f db/rollback/013_down.sql || fail "013_down.sql failed (the chain's newest rollback runs first)"
quiet -f "$down" || fail "$down failed"
quiet -f "$down" || fail "$down is not idempotent"
# The down file ALONE must remove 012's pin rows: re-running 990_before_012 rebuilds the whole pin table and would hide a down file that
# forgot to (that is the deficiency db/tests/rollback_012_deficient/ plants). So look BEFORE it runs.
left="$(q "select coalesce(string_agg('pin|' || role_name || '|' || signature, ' ' order by signature), '') from role_execute_pin where signature like 'export\_%'")"
[[ -z "$left" ]] || fail "the database after the rollback is not the database before 012: the down file left its pin rows behind: $left"
quiet -f db/rollback/990_before_012.sql || fail "990_before_012.sql does not apply after the down"
quiet -f db/rollback/990_before_012.sql || fail "990_before_012.sql is not idempotent"

# 4. identical to the state before 012, and the guard's question is clean
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 012: $(head -14 "$SNAP/diff.txt" | tr '\n' ' ')"
[[ "$(q "select count(*) from role_execute_pin where to_regprocedure(signature) is null")" == 0 ]] \
  || fail "the pin names a function that does not exist after the rollback (the guard would refuse to start)"
[[ "$(q "select (select array_agg(p.oid::regprocedure::text order by p.oid::regprocedure::text) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_app', p.oid, 'execute')) is not distinct from (select array_agg(signature order by signature) from role_execute_pin where role_name = 'portico_app')")" == t ]] \
  || fail "portico_app's EXECUTE set is not its pin after the rollback"

# 5. reversible. The down dropped the cleanup's marker, so the one-shot cleanup must run AGAIN on a re-apply: plant a legacy-shaped row (the table
# is back to its 002 shape, so anything can be written), re-apply, and it must be closed, with the marker back.
quiet -c "insert into tenant (slug, name) values ('rb-legacy', 'RB legacy')"
quiet -c "insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'admin@rb-legacy.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug = 'rb-legacy'"
quiet -c "insert into export_job (tenant_id, requested_by, scope, format, status, storage_key, completed_at) select t.id, u.id, 'full', 'csv', 'complete', 'exports/' || t.id || '/rb.csv', now() from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'rb-legacy'"
quiet -f db/migrations/012_export.sql
[[ "$(q "select count(*) from export_job where failure_code = 'legacy' and status = 'failed' and storage_key is null")" == 1 ]] \
  || fail "the one-shot cleanup did not run again after a down and a re-apply (the down must reset it by dropping its marker)"
[[ "$(q "select count(*) from export_migration_marker where name = 'legacy_cleanup'")" == 1 ]] || fail "the cleanup's marker is not back after the re-apply"
quiet -c "delete from tenant where slug = 'rb-legacy'"
quiet -f db/migrations/013_export_worker.sql
quiet -f db/migrations/990_role_grants.sql
after="$(suite_passes 'after re-applying 012 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

echo "rollback_012: down is idempotent and restores the pre-012 export_job exactly (002 grants, no new columns, index or checks, no export functions, the old pin rows); 012 re-applies ($after passes)"
