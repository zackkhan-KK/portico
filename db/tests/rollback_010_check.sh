#!/usr/bin/env bash
# Proves db/rollback/990_down.sql + db/rollback/010_down.sql put the database back to exactly what it was before 010,
# and that the chain can be re-applied (and applied twice) afterwards. A rollback that is not tested is a leap of faith.
#
#   db/tests/rollback_010_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#   1. migrate 001-009 only and take a snapshot of every fact 010 changes: each security-definer function's owner and
#      who can execute it, portico_app's table and column privileges on the six tables 010 revokes, the two audit
#      policies' expressions, and that no role_execute_pin table exists;
#   2. apply the REST of the chain (010, 990), twice, and run sessions_010 green (control, and "migrate twice stays green");
#   3. run 990_down, 015_down (newest first: 015 sits on top of 010), then 010_down, each twice (idempotent);
#   4. the snapshot taken again must be IDENTICAL (so resolve_session is executable by portico_app again, the write
#      grants are back, the audit policies are 005/008's, every 010 function is gone), and portico_auth must hold nothing;
#   5. re-apply the chain from 010 and sessions_010 is green again with the same pass count.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_010_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/sessions_010_test.sql
SNAP="$(mktemp -d)"
# portico_auth is a CLUSTER-wide role and step 6 dirties it on purpose. However this script ends (a failed step, ^C), leave it
# unprivileged and member of nothing, so the next database, the next test run and the mutation gate never inherit a dirty role.
renormalise() {
  psql -X -q -c "alter role portico_auth nosuperuser nobypassrls nocreaterole nocreatedb noreplication" postgres >/dev/null 2>&1 || true
  psql -X -q -c "revoke pg_read_all_data from portico_auth" postgres >/dev/null 2>&1 || true
}
trap renormalise EXIT
fail() { echo "ROLLBACK 010 CHECK FAILED: $*" >&2; exit 1; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }

snapshot() {
  psql -X -At -d "$DBN" <<'SQL'
select 'fn|' || p.oid::regprocedure::text || '|owner=' || pg_get_userbyid(p.proowner)
       || '|public=' || has_function_privilege('public', p.oid, 'execute')
       || '|app=' || has_function_privilege('portico_app', p.oid, 'execute')
       || '|definer=' || has_function_privilege('portico_definer', p.oid, 'execute')
       || '|path=' || coalesce(array_to_string(p.proconfig, ','), '')
       || '|body=' || md5(p.prosrc)         -- a restored function must be 008's BODY, not just have the right name and grants
from pg_proc p join pg_namespace n on n.oid = p.pronamespace
where n.nspname = 'public' and p.prosecdef
union all
select 'tbl|' || t || '|' || coalesce((select string_agg(privilege_type, ',' order by privilege_type)
                                       from information_schema.role_table_grants g
                                       where g.grantee = 'portico_app' and g.table_name = t), '')
from unnest(array['app_session','auth_token','login_attempt','claim_token','business_account','staff_user','business']) t
union all
select 'col|' || table_name || '|' || string_agg(column_name || ':' || privilege_type, ',' order by column_name, privilege_type)
from information_schema.column_privileges
where grantee = 'portico_app' and table_name in ('app_session','auth_token','login_attempt','claim_token','business_account','staff_user','business')
group by table_name
union all
select 'pol|' || policyname || '|' || cmd || '|' || permissive || '|' || array_to_string(roles, ',') || '|' || coalesce(qual, '') || '|' || coalesce(with_check, '')
from pg_policies
where tablename in ('audit_event', 'app_session', 'auth_token', 'login_attempt', 'claim_token', 'business_account', 'staff_user', 'business')
  and schemaname = 'public'
union all
select 'pin|' || (to_regclass('public.role_execute_pin') is not null)::text
order by 1;
SQL
}

suite_passes() {
  local out
  out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "$1: the suite is not green: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
  grep -c 'NOTICE:  pass  ' <<< "$out"
}

# 1. before 010
for f in db/migrations/*.sql; do
  [[ "$(basename "$f" | cut -c1-3)" > "009" ]] && continue
  quiet -f "$f"
done
snapshot > "$SNAP/before.txt"
[[ -s "$SNAP/before.txt" ]] || fail "the snapshot before 010 is empty"

# 2. the rest of the chain, TWICE, and the suite green
for round in 1 2; do
  for f in db/migrations/*.sql; do
    [[ "$(basename "$f" | cut -c1-3)" < "010" ]] && continue
    quiet -f "$f"
  done
done
before="$(suite_passes 'after applying 010 and 990 twice')"
snapshot > "$SNAP/during.txt"
cmp -s "$SNAP/before.txt" "$SNAP/during.txt" && fail "the snapshot did not change when 010 and 990 were applied (the check proves nothing)"

# 3. down, newest first, each twice
# ROLLBACK_FILE_010 overrides 010_down.sql; it exists only to prove this check goes red against a deficient rollback.
# 015 is applied on top of 010 and depends on its roles, so it comes down first (newest first): 990_down, 015_down, then 010_down.
for down in db/rollback/990_down.sql db/rollback/015_down.sql "${ROLLBACK_FILE_010:-db/rollback/010_down.sql}"; do
  quiet -f "$down" || fail "$down failed"
  quiet -f "$down" || fail "$down is not idempotent"
done

# 4. identical to the state before 010; portico_auth holds nothing
snapshot > "$SNAP/after.txt"
diff -u "$SNAP/before.txt" "$SNAP/after.txt" > "$SNAP/diff.txt" || fail "the database after the rollback is not the database before 010: $(head -12 "$SNAP/diff.txt" | tr '\n' ' ')"
q() { psql -X -At -d "$DBN" -c "$1"; }
[[ "$(q "select count(*) from pg_roles where rolname = 'portico_auth'")" == 1 ]] || fail "portico_auth should remain (a role is cluster-wide) but is gone"
[[ "$(q "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relkind in ('r','v','m','p','f','S') and (has_table_privilege('portico_auth', c.oid, 'select, insert, update, delete, truncate, references, trigger') or has_any_column_privilege('portico_auth', c.oid, 'select, insert, update, references'))")" == 0 ]] \
  || fail "portico_auth still holds a table, column or sequence privilege"
[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and has_function_privilege('portico_auth', p.oid, 'execute') and not has_function_privilege('public', p.oid, 'execute')")" == 0 ]] \
  || fail "portico_auth can still execute a function that is not executable by PUBLIC"
[[ "$(q "select count(*) from pg_auth_members where member = 'portico_auth'::regrole")" == 0 ]] || fail "portico_auth is a member of another role"

# 5. reversible
for f in db/migrations/*.sql; do
  [[ "$(basename "$f" | cut -c1-3)" < "010" ]] && continue
  quiet -f "$f"
done
after="$(suite_passes 'after re-applying 010 and 990')"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying ($before before, $after after)"

# 6. a portico_auth that already exists with every dangerous attribute (a role outlives databases) is normalised by 010, and its
# LOGIN setting is left alone. This lives HERE and not in the suite on purpose: ALTER ROLE changes a cluster-wide catalog row,
# and the mutation gate runs suites in parallel against clones of one cluster, so a suite must never dirty a shared role.
login_before="$(q "select rolcanlogin from pg_roles where rolname = 'portico_auth'")"
psql -X -q -v ON_ERROR_STOP=1 -d "$DBN" -c "alter role portico_auth superuser bypassrls createrole createdb replication" || fail "could not dirty portico_auth"
psql -X -q -v ON_ERROR_STOP=1 -d "$DBN" -c "grant pg_read_all_data to portico_auth" || fail "could not give portico_auth a membership"
for f in db/migrations/010_sessions_tokens.sql db/migrations/990_role_grants.sql; do quiet -f "$f"; done
[[ "$(q "select count(*) from pg_roles where rolname = 'portico_auth' and not rolsuper and not rolbypassrls and not rolcreaterole and not rolcreatedb and not rolreplication and rolcanlogin = '$login_before'")" == 1 ]] \
  || fail "re-applying 010 did not normalise a portico_auth that had every dangerous attribute (or changed its LOGIN setting)"
[[ "$(q "select count(*) from pg_auth_members where member = 'portico_auth'::regrole")" == 0 ]] \
  || fail "re-applying 010 left portico_auth a member of another role"

echo "rollback_010: a pre-existing privileged portico_auth is normalised; 990_down + 010_down are idempotent and restore the pre-010 state exactly (EXECUTE lists incl. resolve_session, write grants on 6 tables, audit policies, no pin), portico_auth holds nothing, the chain applies twice and re-applies green ($after passes)"
