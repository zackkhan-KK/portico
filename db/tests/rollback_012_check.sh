#!/usr/bin/env bash
# Proves db/rollback/012_down.sql puts the database back to exactly what it was before 012, and that 012 can be re-applied.
# A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_012_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   1. migrate everything BEFORE 012 (001-010; 990 is applied by hand below) and snapshot every fact 012 changes: portico_app's and
#      portico_definer's privileges on export_job (table and column level), export_job's columns and constraints, the export
#      functions;
#   2. apply 012 and 990 TWICE, and run export_job_test green (control, and "migrate twice stays green");
#   3. run 012_down twice (idempotent);
#   4. the snapshot taken again must be IDENTICAL: the 002 grants are back, no export function, none of 012's columns;
#   5. re-apply 012 and 990 and the suite is green again with the same pass count.
# ROLLBACK_FILE_012 overrides 012_down.sql; it exists only to prove this check goes red against a rollback that does nothing.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_012_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/export_job_test.sql
SNAP="$(mktemp -d)"
fail() { echo "ROLLBACK 012 CHECK FAILED: $*" >&2; exit 1; }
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
select 'fn|' || p.oid::regprocedure::text from pg_proc p join pg_namespace n on n.oid = p.pronamespace
where n.nspname = 'public' and p.proname like 'export\_%'
order by 1;
SQL
}

suite_passes() {
  local out
  out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "$1: the suite is not green: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
  grep -c 'NOTICE:  pass  ' <<< "$out"
}

# 1. before 012
for f in db/migrations/*.sql; do
  [[ "$(basename "$f" | cut -c1-3)" > "011" ]] && continue
  quiet -f "$f"
done
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 012 is empty"

# 2. 012 and 990, TWICE, and the suite green
for round in 1 2; do
  for f in db/migrations/012_*.sql db/migrations/990_*.sql; do quiet -f "$f"; done
done
before="$(suite_passes 'after applying 012 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 012 was applied (the check proves nothing)"

# 3. down, twice
down="${ROLLBACK_FILE_012:-db/rollback/012_down.sql}"
quiet -f "$down" || fail "$down failed"
quiet -f "$down" || fail "$down is not idempotent"

# 4. identical to the state before 012
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 012: $(head -14 "$SNAP/diff.txt" | tr '\n' ' ')"

# 5. reversible
quiet -f db/migrations/012_export.sql
quiet -f db/migrations/990_role_grants.sql
after="$(suite_passes 'after re-applying 012 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

echo "rollback_012: down is idempotent and restores the pre-012 export_job exactly (002 grants, no new columns, no export functions); 012 re-applies ($after passes)"
