-- Portico 010 DOWN. Executable, idempotent, run as a superuser. Run BEFORE 009_down.sql and 008_down.sql.
--
-- Removes what 010 added and restores what it changed: its definer functions, the claim_business
-- definition 008 shipped, the email-change trigger, the definer policies and grants it created, the
-- constraints and indexes it added, claim_token.recipient_email, and portico_app's insert/update on the
-- session and token tables (003's grants).
--
-- WHAT IT DOES NOT DO
--   * It does not touch data in app_session, auth_token, business_account or login_attempt, EXCEPT that every
--     surviving session is REVOKED first. 005's resolve_session (still granted to portico_app) reads
--     app_session directly and would otherwise keep honouring sessions that 010's session_validate was the
--     only one to age out, re-validate against the person, or tie to a password change.
--   * It does not drop app_staff(): it is a harmless read of a setting, 010 created it with `create or
--     replace`, and a later migration may already use it. (008_down.sql does not need it gone.)
--   * It does not drop claim_token rows. Dropping recipient_email loses the recipient the open tokens were
--     issued to; they become tokens the restored claim_business accepts without an address check, which is
--     008's behaviour, so burn them: see the update below.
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

-- 1. Nobody keeps a session minted under 010's rules.
update app_session set revoked_at = now() where revoked_at is null;

-- 2. Open claim tokens were bound to an email address that 008's claim_business does not check: burn them.
do $r$
begin
  if exists (select 1 from information_schema.columns
             where table_schema = 'public' and table_name = 'claim_token' and column_name = 'recipient_email') then
    update claim_token set consumed_at = now() where consumed_at is null;
  end if;
end $r$;

-- 3. The trigger and its function.
do $r$
begin
  if exists (select 1 from pg_trigger where tgname = 'business_claim_invalidate' and tgrelid = 'public.business'::regclass) then
    drop trigger business_claim_invalidate on business;
  end if;
end $r$;
drop function if exists invalidate_claim_tokens_on_email_change();

-- 4. 010's functions.
drop function if exists record_app_auth_event(uuid, text, citext, inet, jsonb);
drop function if exists session_create(uuid, text, inet, text, text);
drop function if exists session_validate(uuid, text);
drop function if exists session_revoke(uuid, text);
drop function if exists session_revoke_all(uuid, text);
drop function if exists begin_business_login(uuid, citext);
drop function if exists record_business_login_failure(uuid, uuid);
drop function if exists token_issue(uuid, text, text, uuid, citext);
drop function if exists token_consume(uuid, text, text, boolean);
drop function if exists register_business_account(uuid, text, text);

-- 5. claim_business back to the definition 008 shipped (account from the session; no email binding).
create or replace function claim_business(p_tenant uuid, p_token_hash text)
returns table (business_id uuid, legal_name text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_account uuid := app_account(); v_token record; v_biz record;
begin
  perform assert_session_tenant(p_tenant);

  if v_account is null or app_actor_type() is distinct from 'business' then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  if not exists (select 1 from business_account a
                 where a.id = v_account and a.tenant_id = p_tenant
                   and a.status = 'active' and a.email_verified_at is not null) then
    raise exception 'claim_account_not_eligible' using errcode = '42501';
  end if;

  select * into v_token from claim_token c
  where c.tenant_id = p_tenant and c.token_hash = p_token_hash
    and c.consumed_at is null and c.expires_at > now()
  for update;
  if not found then
    raise exception 'claim_token_invalid' using errcode = '22023';
  end if;

  select * into v_biz from business b
  where b.id = v_token.business_id and b.tenant_id = p_tenant for update;
  -- A token whose business is not in this tenant (or is gone) is not a claim token here. Without
  -- this, v_biz is NULL, the bind below updates nothing, and the token is still consumed.
  if not found then
    raise exception 'claim_token_invalid' using errcode = '22023';
  end if;

  if v_biz.account_id is not null then
    raise exception 'business_already_claimed' using errcode = '22023';
  end if;

  update business set account_id = v_account where id = v_biz.id;
  update claim_token set consumed_at = now() where id = v_token.id;

  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'business', v_account, 'claim.consumed', 'business', v_biz.id,
          jsonb_build_object('account_id', v_account));

  return query select v_biz.id, v_biz.legal_name;
end $fn$;

-- 6. The definer policies 010 created.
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

-- 7. 010's grants to the definer, back to 008's exact set.
revoke insert on app_session from portico_definer;
revoke update (revoked_at, last_seen_at) on app_session from portico_definer;
revoke insert on business_account from portico_definer;
revoke update (failed_logins, locked_until, last_login_at, email_verified_at, status) on business_account from portico_definer;
revoke update (last_login_at) on staff_user from portico_definer;
revoke insert on claim_token from portico_definer;
revoke all on auth_token from portico_definer;

-- 8. Constraints, indexes and the column 010 added.
alter table claim_token drop constraint if exists claim_token_hash_hex;
alter table claim_token drop constraint if exists claim_token_expiry_after_created;
alter table claim_token drop constraint if exists claim_token_expiry_max_72h;
alter table auth_token  drop constraint if exists auth_token_hash_hex;
alter table auth_token  drop constraint if exists auth_token_expiry_after_created;
alter table app_session drop constraint if exists app_session_hash_hex;
alter table app_session drop constraint if exists app_session_expiry_after_issued;
drop index if exists claim_token_one_open_per_business;
drop index if exists auth_token_one_open_per_account_purpose;
-- app_session_expires_idx and login_attempt_attempted_idx are KEPT: the retention job (W1.1c) uses them.
alter table claim_token drop column if exists recipient_email;

-- 8a. record_staff_login_failure back to 007's definition (010 made it keep an active lock and audit a new one).
create or replace function record_staff_login_failure(p_tenant uuid, p_staff_id uuid)
returns timestamptz
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_email    citext;
  v_failures bigint;
  v_locked   timestamptz;
begin
  perform assert_session_tenant(p_tenant);

  -- Lock the row BEFORE counting, so the count is taken after any concurrent
  -- attempt on this account has committed its own.
  select s.email into v_email
  from staff_user s
  where s.id = p_staff_id and s.tenant_id = p_tenant
  for update;
  if not found then
    return null;  -- another tenant's staff id, or none: do nothing, reveal nothing
  end if;

  select count(*) into v_failures
  from login_attempt l
  where l.tenant_id = p_tenant and l.actor_type = 'staff'
    and l.email = v_email and not l.succeeded
    and l.attempted_at > now() - interval '15 minutes';

  update staff_user u
  set failed_logins = u.failed_logins + 1,
      locked_until  = case when v_failures >= 10 and u.failed_logins + 1 >= 10
                           then now() + interval '15 minutes'
                           else u.locked_until end
  where u.id = p_staff_id and u.tenant_id = p_tenant
  returning u.locked_until into v_locked;

  return v_locked;
end $fn$;

-- 8b. The audit policies as 005 and 008 left them (010 added staff attribution to both).
alter policy audit_append on audit_event
  with check (
    tenant_id = app_tenant()
    and actor_type = app_actor_type()
    and (app_actor_type() <> 'business' or actor_id = app_account())
  );
alter policy definer_insert_actor_type on audit_event to portico_definer
  with check (
    (actor_type = 'system') or (actor_type = 'business' and app_actor_type() = 'business' and actor_id = app_account())
  );

-- 8c. business: the column grants 010 replaced the table grant with go, and the table grant is back.
do $r$
declare cols text;
begin
  select string_agg(quote_ident(column_name), ', ' order by ordinal_position) into cols
  from information_schema.columns where table_schema = 'public' and table_name = 'business';
  execute format('revoke insert (%s), update (%s) on business from portico_app', cols, cols);
  grant insert, update on business to portico_app;
end $r$;

-- 9. portico_app's writes on the session, token and account tables, as 002-003 left them.
grant insert, update on app_session, auth_token, login_attempt to portico_app;
grant insert, update, delete on claim_token, business_account, staff_user to portico_app;

-- 10. EXECUTE as 005-009 left it: the sign-in functions go back to portico_app (010 moved them to portico_auth),
-- and the definer loses the one non-definer function 010 let it call. The two retention indexes are KEPT on
-- purpose (W1.1c adds the retention job that uses them), so they are not dropped in section 8's list above.
do $r$
declare f text;
begin
  foreach f in array array[
    'begin_staff_login(uuid,citext)', 'claim_business(uuid,text)', 'record_auth_event(uuid,text,citext,inet,jsonb)', 'record_login_attempt(uuid,text,citext,boolean,inet)',
    'record_staff_login_failure(uuid,uuid)', 'resolve_business_login(uuid,citext)', 'resolve_session(uuid,text)',
    'resolve_staff_login(uuid,citext)'] loop
    if to_regprocedure(f) is not null then execute format('grant execute on function %s to portico_app', f); end if;
  end loop;
end $r$;
revoke execute on function app_staff() from portico_definer;

-- 11. portico_auth: everything it was granted IN THIS DATABASE goes. The role itself stays: a role is
-- cluster-wide, other databases may still use it, and with no privileges anywhere it can do nothing.
do $r$
begin
  if exists (select 1 from pg_roles where rolname = 'portico_auth') then
    execute 'drop owned by portico_auth';
  end if;
end $r$;

commit;
