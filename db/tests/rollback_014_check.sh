#!/usr/bin/env bash
# Proves db/rollback/990_down.sql + db/rollback/014_down.sql + db/rollback/990_before_014.sql put the database back to exactly what it
# was before 014, and that the chain can be re-applied (and applied twice) afterwards. A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_014_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   0. FRESHNESS: 990_before_014.sql must be 990 itself minus the one reset_business_password pin line, mechanically (so a 990 that gained a pin since is caught
#      here, not at the rollback that needed it);
#   1. migrate everything BEFORE 014 and apply 990_before_014 (the 990 as it was), and snapshot every fact 014 changes: each
#      security-definer function's owner, EXECUTE list, search_path and BODY (so token_issue and token_consume must be 010's bodies
#      again, not just have the right names), the definer's column privileges on business_account, the constraints and the indexes on auth_token,
#      and the pinned EXECUTE lists;
#   2. apply the rest of the chain (014, 990), twice, and run password_reset_014_test.sql green;
#   2b. the constraint's PRE-CHECK: a reset token that lives longer than an hour, planted where the constraint is missing, makes 014 refuse, naming the COUNT of
#      offending rows; once it is removed 014 applies and the constraint is validated;
#   3. there ARE open reset tokens now (the suite leaves some); run 990_down, 014_down and 990_before_014, each down file twice (idempotent);
#   4. the snapshot taken again must be IDENTICAL, reset_business_password must be gone, and ZERO open reset tokens remain (014_down burns them: a link must not
#      come back to life if 014 is applied again);
#   5. re-apply 014 and 990 and the suite is green again with the same pass count.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_014_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/password_reset_014_test.sql
# BEFORE_FILE_014 and ROLLBACK_FILE_014 override the two files under test; they exist only to prove (rollback_014_deficient_check.sh) that this check goes red against a deficient one.
BEFORE_FILE="${BEFORE_FILE_014:-db/rollback/990_before_014.sql}"
DOWN_FILE="${ROLLBACK_FILE_014:-db/rollback/014_down.sql}"
SNAP="$(mktemp -d)"
fail() { echo "ROLLBACK 014 CHECK FAILED: $*" >&2; exit 1; }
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
where grantee in ('portico_app', 'portico_auth', 'portico_definer') and table_name in ('business_account', 'auth_token', 'app_session')
group by table_name, grantee
union all
select 'con|' || conname || '|' || pg_get_constraintdef(oid) from pg_constraint where conrelid = 'public.auth_token'::regclass
union all
select 'idx|' || indexdef from pg_indexes where schemaname = 'public' and tablename = 'auth_token'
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

# 0. freshness: 990_before_014.sql is 990 itself minus the reset pin, from its own first line on (the file's header is the five lines above it)
if ! stale="$(diff <(grep -v "'reset_business_password(" db/migrations/990_role_grants.sql) <(awk '/^-- Portico 990:/{p=1} p' "$BEFORE_FILE"))"; then
  fail "$BEFORE_FILE is stale: it is not db/migrations/990_role_grants.sql minus the reset_business_password pin. Refresh it from the integrated 990 (git show <integration>:db/migrations/990_role_grants.sql, minus that one line). First differences: $(head -8 <<< "$stale" | tr '\n' ' ')"
fi

# 1. before 014: every migration below 014, and the 990 as it was before 014 (not the current 990, which pins 014's function)
for f in db/migrations/*.sql; do
  b="$(basename "$f")"
  [[ "$(cut -c1-3 <<< "$b")" > "013" ]] && continue
  quiet -f "$f"
done
quiet -f "$BEFORE_FILE"
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 014 is empty"

# 2. the rest of the chain, TWICE, and the suite green
migrate_from_014
migrate_from_014
before="$(suite_passes 'after applying 014 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 014 and 990 were applied (the check proves nothing)"

# 2b. the pre-check: a reset token that outlives its hour (planted with the constraint removed) makes 014 refuse, and the refusal names the count
quiet -c "alter table auth_token drop constraint auth_token_reset_expiry_max_1h"
quiet -c "insert into auth_token (tenant_id, purpose, account_id, email, token_hash, created_at, expires_at)
          select a.tenant_id, 'password_reset', a.id, a.email, repeat(md5('precheck-' || a.id::text), 2), now() - interval '5 hours', now() - interval '2 hours'
          from business_account a
          where not exists (select 1 from auth_token t where t.account_id = a.id and t.purpose = 'password_reset' and t.consumed_at is null)
          order by a.id limit 1"
[[ "$(q "select count(*) from auth_token where purpose = 'password_reset' and expires_at > created_at + interval '1 hour'")" == 1 ]] || fail "could not plant the offending reset token"
if out="$(PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/014_password_reset.sql 2>&1)"; then
  fail "014 applied although a reset token lives longer than an hour"
fi
grep -q "014: 1 auth_token row(s) with purpose password_reset live longer than one hour" <<< "$out" \
  || fail "014 refused, but not with the count of offending rows: $(head -c 300 <<< "$out")"
[[ "$(q "select count(*) from pg_constraint where conname = 'auth_token_reset_expiry_max_1h'")" == 0 ]] || fail "the refused 014 left a constraint behind (its transaction should have rolled back)"
quiet -c "delete from auth_token where purpose = 'password_reset' and expires_at > created_at + interval '1 hour'"
quiet -f db/migrations/014_password_reset.sql
[[ "$(q "select convalidated from pg_constraint where conname = 'auth_token_reset_expiry_max_1h'")" == t ]] || fail "re-applying 014 did not leave the one-hour constraint validated"
quiet -f db/migrations/990_role_grants.sql

# 3. down, newest first, each twice; then the 990 as it was. There must be something for 014_down to burn.
[[ "$(q "select count(*) from auth_token where purpose = 'password_reset' and consumed_at is null")" -gt 0 ]] \
  || fail "no open reset token exists before the rollback (the burn in 014_down would be tested against nothing)"
for down in db/rollback/990_down.sql "$DOWN_FILE"; do
  quiet -f "$down" || fail "$down failed"
  quiet -f "$down" || fail "$down is not idempotent"
done
quiet -f "$BEFORE_FILE" || fail "990_before_014.sql failed"
quiet -f "$BEFORE_FILE" || fail "990_before_014.sql is not idempotent"

# 4. identical to the state before 014; nothing of 014's left; no reset link alive
open_left="$(q "select count(*) from auth_token where purpose = 'password_reset' and consumed_at is null")"
[[ "$open_left" == 0 ]] || fail "$open_left open password_reset token(s) remain after 014_down: a reset link would come back to life if 014 were applied again"
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 014: $(head -12 "$SNAP/diff.txt" | tr '\n' ' ')"
[[ "$(q "select to_regprocedure('reset_business_password(uuid,text,text,inet,text)') is null")" == t ]] || fail "reset_business_password survived the rollback"

# 5. reversible
migrate_from_014
after="$(suite_passes 'after re-applying 014 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

echo "rollback_014: 990_before_014 is 990 minus the reset pin; 014's pre-check names the offending count; 990_down + 014_down + 990_before_014 are idempotent, burn every open reset link and restore the pre-014 state exactly (function bodies of token_issue and token_consume, EXECUTE pins, definer column grants, auth_token constraints and indexes), the chain applies twice and re-applies green ($after passes)"
