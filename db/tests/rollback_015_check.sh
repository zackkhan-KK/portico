#!/usr/bin/env bash
# Proves db/rollback/990_down.sql + db/rollback/015_down.sql + db/rollback/990_before_015.sql put the database back to exactly what it
# was before 015, and that the chain can be re-applied (and applied twice) afterwards. A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_015_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   0. FRESHNESS: 990_before_015.sql must be 990 itself minus the one consume_staff_mfa_step pin line, mechanically (so a 990 that gained a pin since is caught
#      here, not at the rollback that needed it);
#   1. migrate everything BEFORE 015 and apply 990_before_015 (the 990 as it was), and snapshot every fact 015 changes: each security-definer function's
#      owner, EXECUTE list, search_path, lock_timeout (the whole proconfig) and BODY, the login roles' and the definer's column privileges on staff_user,
#      and the pinned EXECUTE lists;
#   2. apply the rest of the chain (015, 990), twice, and run staff_mfa_step_015_test.sql green;
#   3. plant a stored TOTP step on a staff row (the suite leaves some), then run 990_down, 015_down and 990_before_015, each down file twice (idempotent);
#   4. the snapshot taken again must be IDENTICAL, consume_staff_mfa_step must be gone, and every stored TOTP step must still be there (015_down does not
#      touch the values of 008's column);
#   5. re-apply 015 and 990 and the suite is green again with the same pass count.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_015_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/staff_mfa_step_015_test.sql
# BEFORE_FILE_015 and ROLLBACK_FILE_015 override the two files under test; they exist only to prove (rollback_015_deficient_check.sh) that this check goes red against a deficient one.
BEFORE_FILE="${BEFORE_FILE_015:-db/rollback/990_before_015.sql}"
DOWN_FILE="${ROLLBACK_FILE_015:-db/rollback/015_down.sql}"
SNAP="$(mktemp -d)"
fail() { echo "ROLLBACK 015 CHECK FAILED: $*" >&2; exit 1; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }
q() { psql -X -At -d "$DBN" -c "$1"; }

snapshot() {
  psql -X -At -d "$DBN" <<'SQL'
select 'fn|' || p.oid::regprocedure::text || '|owner=' || pg_get_userbyid(p.proowner)
       || '|public=' || has_function_privilege('public', p.oid, 'execute')
       || '|app=' || has_function_privilege('portico_app', p.oid, 'execute')
       || '|auth=' || has_function_privilege('portico_auth', p.oid, 'execute')
       || '|definer=' || has_function_privilege('portico_definer', p.oid, 'execute')
       || '|path=' || coalesce(array_to_string(p.proconfig, ','), '')
       || '|body=' || md5(p.prosrc)
from pg_proc p join pg_namespace n on n.oid = p.pronamespace
where n.nspname = 'public' and p.prosecdef
union all
select 'col|' || table_name || '|' || grantee || '|' || string_agg(column_name || ':' || privilege_type, ',' order by column_name, privilege_type)
from information_schema.column_privileges
where grantee in ('portico_app', 'portico_auth', 'portico_definer') and table_name = 'staff_user'
group by table_name, grantee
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

migrate_from_015() {
  for f in db/migrations/*.sql; do
    [[ "$(basename "$f" | cut -c1-3)" < "015" ]] && continue
    quiet -f "$f"
  done
}

# 0. freshness: 990_before_015.sql is 990 itself minus the consume pin, from its own first line on (the file's header is the lines above it)
if ! stale="$(diff <(grep -v "'consume_staff_mfa_step(" db/migrations/990_role_grants.sql) <(awk '/^-- Portico 990:/{p=1} p' "$BEFORE_FILE"))"; then
  fail "$BEFORE_FILE is stale: it is not db/migrations/990_role_grants.sql minus the consume_staff_mfa_step pin. Refresh it from the integrated 990 (git show <integration>:db/migrations/990_role_grants.sql, minus that one line). First differences: $(head -8 <<< "$stale" | tr '\n' ' ')"
fi

# 1. before 015: every migration below 015, and the 990 as it was before 015 (not the current 990, which pins 015's function)
for f in db/migrations/*.sql; do
  b="$(basename "$f")"
  [[ "$(cut -c1-3 <<< "$b")" > "014" ]] && continue
  quiet -f "$f"
done
quiet -f "$BEFORE_FILE"
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 015 is empty"

# 2. the rest of the chain, TWICE, and the suite green
migrate_from_015
migrate_from_015
before="$(suite_passes 'after applying 015 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 015 and 990 were applied (the check proves nothing)"

# 3. stored steps exist (the suite leaves some), then down, newest first, each twice; then the 990 as it was
steps_before="$(q "select coalesce(string_agg(id::text || '=' || mfa_last_used_step, ',' order by id), '') from staff_user where mfa_last_used_step is not null")"
[[ -n "$steps_before" ]] || fail "no stored TOTP step exists before the rollback (the 'values survive' check would test nothing)"
for down in db/rollback/990_down.sql "$DOWN_FILE"; do
  quiet -f "$down" || fail "$down failed"
  quiet -f "$down" || fail "$down is not idempotent"
done
quiet -f "$BEFORE_FILE" || fail "990_before_015.sql failed"
quiet -f "$BEFORE_FILE" || fail "990_before_015.sql is not idempotent"

# 4. identical to the state before 015; nothing of 015's left; the stored steps are untouched
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 015: $(head -12 "$SNAP/diff.txt" | tr '\n' ' ')"
[[ "$(q "select to_regprocedure('consume_staff_mfa_step(uuid,uuid,bigint)') is null")" == t ]] || fail "consume_staff_mfa_step survived the rollback"
steps_after="$(q "select coalesce(string_agg(id::text || '=' || mfa_last_used_step, ',' order by id), '') from staff_user where mfa_last_used_step is not null")"
[[ "$steps_before" == "$steps_after" ]] || fail "the stored TOTP steps changed in the rollback (before: $steps_before; after: $steps_after)"

# 5. reversible
migrate_from_015
after="$(suite_passes 'after re-applying 015 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

echo "rollback_015: 990_before_015 is 990 minus the consume pin; 990_down + 015_down + 990_before_015 are idempotent and restore the pre-015 state exactly (function owners, EXECUTE lists, search_path and lock_timeout, bodies, the staff_user column grants of every login role and the definer, the pinned lists), the stored TOTP steps survive, the chain applies twice and re-applies green ($after passes)"
