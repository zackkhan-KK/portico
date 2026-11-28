#!/usr/bin/env bash
# Proves db/rollback/990_down.sql + db/rollback/014_down.sql + db/rollback/990_before_014.sql put the database back to exactly what it
# was before 014, and that the chain can be re-applied (and applied twice) afterwards. A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_014_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   1. migrate everything BEFORE 014 and apply 990_before_014 (the 990 as it was), and snapshot every fact 014 changes: each
#      security-definer function's owner, EXECUTE list, search_path and BODY (so token_issue and token_consume must be 010's bodies
#      again, not just have the right names), the definer's column privileges on business_account, the constraints on auth_token,
#      and the pinned EXECUTE lists;
#   2. apply the rest of the chain (014, 990), twice, and run password_reset_014_test.sql green;
#   3. run 990_down, 014_down and 990_before_014, each down file twice (idempotent);
#   4. the snapshot taken again must be IDENTICAL, and reset_business_password must be gone;
#   5. re-apply 014 and 990 and the suite is green again with the same pass count.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_014_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/password_reset_014_test.sql
SNAP="$(mktemp -d)"
fail() { echo "ROLLBACK 014 CHECK FAILED: $*" >&2; exit 1; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }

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
where grantee in ('portico_app', 'portico_auth', 'portico_definer') and table_name in ('business_account', 'auth_token', 'app_session')
group by table_name, grantee
union all
select 'con|' || conname || '|' || pg_get_constraintdef(oid) from pg_constraint where conrelid = 'public.auth_token'::regclass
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

migrate_from_014() {
  for f in db/migrations/*.sql; do
    [[ "$(basename "$f" | cut -c1-3)" < "014" ]] && continue
    quiet -f "$f"
  done
}

# 1. before 014: every migration below 014, and the 990 as it was before 014 (not the current 990, which pins 014's function)
for f in db/migrations/*.sql; do
  b="$(basename "$f")"
  [[ "$(cut -c1-3 <<< "$b")" > "013" ]] && continue
  quiet -f "$f"
done
quiet -f db/rollback/990_before_014.sql
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 014 is empty"

# 2. the rest of the chain, TWICE, and the suite green
migrate_from_014
migrate_from_014
before="$(suite_passes 'after applying 014 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 014 and 990 were applied (the check proves nothing)"

# 3. down, newest first, each twice; then the 990 as it was
# ROLLBACK_FILE_014 overrides 014_down.sql; it exists only to prove this check goes red against a deficient rollback.
for down in db/rollback/990_down.sql "${ROLLBACK_FILE_014:-db/rollback/014_down.sql}"; do
  quiet -f "$down" || fail "$down failed"
  quiet -f "$down" || fail "$down is not idempotent"
done
quiet -f db/rollback/990_before_014.sql || fail "990_before_014.sql failed"
quiet -f db/rollback/990_before_014.sql || fail "990_before_014.sql is not idempotent"

# 4. identical to the state before 014
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 014: $(head -12 "$SNAP/diff.txt" | tr '\n' ' ')"
[[ "$(psql -X -At -d "$DBN" -c "select to_regprocedure('reset_business_password(uuid,text,text)') is null")" == t ]] || fail "reset_business_password survived the rollback"

# 5. reversible
migrate_from_014
after="$(suite_passes 'after re-applying 014 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

echo "rollback_014: 990_down + 014_down + 990_before_014 are idempotent and restore the pre-014 state exactly (function bodies of token_issue and token_consume, EXECUTE pins, definer column grants, auth_token constraints), the chain applies twice and re-applies green ($after passes)"
