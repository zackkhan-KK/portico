-- Portico 010 DOWN. Executable, idempotent, run as a superuser. Run BEFORE 008_down.sql.
--
-- Removes everything 010 added: its eight security-definer functions and the app_staff() helper, the
-- definer policies it created, and the grants it made to portico_definer. 008's own functions, grants and
-- policies are untouched. Data is not touched: app_session, auth_token and business_account rows stay
-- (a rolled-back database simply cannot create or validate server-side sessions any more, so every
-- signed-in user is signed out; claim tokens issued through token_issue stay valid rows).
--
-- Tested by db/tests/rollback_008_check.sh, which applies every later down file before 008_down.sql.
-- The drops below are the directed rollback of 010's objects, not ad hoc.

begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '010 down must run as a superuser (current role: %)', current_user;
  end if;
end $r$;

drop function if exists session_create(uuid, text, inet, text);
drop function if exists session_validate(uuid, text);
drop function if exists session_revoke(uuid, text);
drop function if exists begin_business_login(uuid, citext);
drop function if exists record_business_login_failure(uuid, uuid);
drop function if exists token_issue(uuid, text, text, uuid, citext);
drop function if exists token_consume(uuid, text, text, boolean);
drop function if exists register_business_account(uuid, text, text);
drop function if exists app_staff();

do $r$
declare p record;
begin
  for p in
    select * from (values
      ('app_session', 'definer_insert'), ('app_session', 'definer_update'),
      ('business_account', 'definer_insert'), ('business_account', 'definer_update'),
      ('claim_token', 'definer_insert'),
      ('auth_token', 'definer_select'), ('auth_token', 'definer_insert'), ('auth_token', 'definer_update')
    ) as v(tbl, pol)
  loop
    if exists (select 1 from pg_policies where schemaname = 'public' and tablename = p.tbl and policyname = p.pol) then
      execute format('drop policy %I on %I', p.pol, p.tbl);
    end if;
  end loop;
end $r$;

-- 010's grants, back to 008's exact set (008 itself revokes everything and re-grants, so this is
-- precise rather than approximate).
revoke insert on app_session from portico_definer;
revoke update (revoked_at, last_seen_at) on app_session from portico_definer;
revoke insert on business_account from portico_definer;
revoke update (failed_logins, locked_until, last_login_at, email_verified_at, status) on business_account from portico_definer;
revoke update (last_login_at) on staff_user from portico_definer;
revoke insert on claim_token from portico_definer;
revoke all on auth_token from portico_definer;

commit;
