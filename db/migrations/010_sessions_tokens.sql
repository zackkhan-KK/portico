-- Portico 010: server-side sessions, one-time tokens and business sign-in, all through narrow
-- security-definer functions owned by portico_definer (008). (009 belongs to another workstream.)
--
-- Why functions and not policies: sign-in, session resumption and claim all run BEFORE the
-- caller is an authenticated actor, which is the bootstrap deadlock of docs/NOTES.md again
-- (sessions, staff_user, business_account, claim_token are staff-only or tenant-only under RLS).
-- Each function below does one thing, asserts the session tenant, pins search_path in its own
-- definition, and takes the caller's IDENTITY from the verified session context the application
-- set after it verified a credential (app.actor_type, app.staff_id, app.account_id), never from a
-- parameter. portico_app cannot read or write app_session, auth_token or any credential directly.
--
--   session_create(tenant, token_hash, ip, user_agent)
--       Issues a session for the actor already established in the transaction. The token itself
--       never reaches the database, only its SHA-256 (hex). It also resets the sign-in counters
--       (so the reset happens through a definer function, not a staff-actor UPDATE).
--   session_validate(tenant, token_hash)
--       Resolves a cookie to an actor, enforcing revocation, an 8 h absolute lifetime, a 30 min
--       idle timeout and that the person is STILL active (a suspension ends their sessions).
--   session_revoke(tenant, token_hash)
--       Logout. Idempotent. Revocation takes effect on the very next request.
--   begin_business_login / record_business_login_failure
--       The business twins of 007's pair: a per-account advisory lock (3 s wait, then 55P03) and a
--       failure counter that counts login_attempt rows itself.
--   token_issue(tenant, purpose, token_hash, business_id, email)
--       'claim_invitation' (staff only; single outstanding token per business, 24 h) and
--       'email_verification' (anonymous resend; reveals nothing about whether an account exists).
--   token_consume(tenant, purpose, token_hash, consume)
--       Looks a token up (consume := false: the claim page's confirmation) or burns it. An unknown,
--       expired and used token are the same error. Consuming an email_verification token verifies
--       the account.
--   register_business_account(tenant, claim_token_hash, password_hash)
--       Creates the business account for the invited contact email, and ONLY through a valid claim
--       token (it proves control of that mailbox, so the account is created verified). It does not
--       consume the token: claim_business does that, in the same transaction, so a failed bind
--       leaves no account behind.
--
-- The application sets the actor GUCs only after a verification (password, or claim token), and
-- runs session_create and claim_business in the same transaction as that verification. From then on
-- app.actor_type, app.account_id and app.staff_id come ONLY from a validated app_session row
-- (SessionContextMiddleware); a cookie, header or body can never name them.
--
-- KNOWN RESIDUAL (not fixed here, recorded so nobody assumes otherwise): 005's audit_append policy
-- trusts app.actor_type and app.account_id for portico_app, and portico_app can set them with
-- set_config in any statement it can run. The definer functions are protected against that (their
-- restrictive policies bound the audit rows they write, and they derive identity from app.* only
-- after the application has verified it), but a SQL-injection-grade compromise of the application
-- role could still forge an audit row's actor. Closing it needs the application to stop being able to
-- set those settings (a signed context, or a definer-only setter), which is a later slice.
--
-- ROLLBACK: db/rollback/010_down.sql.

begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '010 must run as a superuser (current role: %)', current_user;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'portico_definer') then
    raise exception 'portico_definer does not exist: apply 008 first';
  end if;
end $r$;

-- The staff id the application established after verifying a staff member (set with app.actor_type).
create or replace function app_staff() returns uuid
language sql stable as $$
  select nullif(current_setting('app.staff_id', true), '')::uuid
$$;

-- ---------------------------------------------------------------------------
-- Privileges, on top of 008's (008 starts from nothing, so it must run before this file; this
-- file re-grants on every run). Column level wherever a function writes only some columns.
-- ---------------------------------------------------------------------------
grant execute on function app_staff() to portico_definer;

grant insert                                               on app_session      to portico_definer;  -- session_create
grant update (revoked_at, last_seen_at)                    on app_session      to portico_definer;  -- session_revoke, session_validate
grant insert                                               on business_account to portico_definer;  -- register_business_account
grant update (failed_logins, locked_until, last_login_at, email_verified_at, status)
                                                           on business_account to portico_definer;  -- session_create, record_business_login_failure, token_consume
grant update (last_login_at)                               on staff_user       to portico_definer;  -- session_create
grant insert                                               on claim_token      to portico_definer;  -- token_issue
grant select, insert                                       on auth_token       to portico_definer;  -- token_issue, token_consume
grant update (consumed_at)                                 on auth_token       to portico_definer;  -- token_issue, token_consume

-- ---------------------------------------------------------------------------
-- Policies for portico_definer on the tables above: tenant-bound, one per command.
-- ---------------------------------------------------------------------------
do $r$
declare
  p record;
  t constant text := 'tenant_id = app_tenant()';
begin
  for p in
    select * from (values
      ('app_session',      'insert', null, t),
      ('app_session',      'update', t,    t),
      ('business_account', 'insert', null, t),
      ('business_account', 'update', t,    t),
      ('claim_token',      'insert', null, t),
      ('auth_token',       'select', t,    null),
      ('auth_token',       'insert', null, t),
      ('auth_token',       'update', t,    t)
    ) as v(tbl, cmd, using_expr, check_expr)
  loop
    if exists (select 1 from pg_policies
               where schemaname = 'public' and tablename = p.tbl and policyname = 'definer_' || p.cmd) then
      execute format('alter policy %I on %I to portico_definer%s%s',
                     'definer_' || p.cmd, p.tbl,
                     case when p.using_expr is null then '' else ' using (' || p.using_expr || ')' end,
                     case when p.check_expr is null then '' else ' with check (' || p.check_expr || ')' end);
    else
      execute format('create policy %I on %I for %s to portico_definer%s%s',
                     'definer_' || p.cmd, p.tbl, p.cmd,
                     case when p.using_expr is null then '' else ' using (' || p.using_expr || ')' end,
                     case when p.check_expr is null then '' else ' with check (' || p.check_expr || ')' end);
    end if;
  end loop;
end $r$;

-- ---------------------------------------------------------------------------
-- Sessions
-- ---------------------------------------------------------------------------
create or replace function session_create(p_tenant uuid, p_token_hash text, p_ip inet, p_user_agent text)
returns table (session_id uuid, expires_at timestamptz)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_actor   text        := app_actor_type();
  v_staff   uuid        := app_staff();
  v_account uuid        := app_account();
  v_id      uuid;
  v_expires timestamptz := now() + interval '8 hours';
begin
  perform assert_session_tenant(p_tenant);
  if p_token_hash is null or p_token_hash !~ '^[0-9a-f]{64}$' then
    raise exception 'session_token_invalid' using errcode = '22023';
  end if;

  if v_actor = 'staff' and v_staff is not null then
    if not exists (select 1 from staff_user u
                   where u.id = v_staff and u.tenant_id = p_tenant and u.status = 'active') then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    update staff_user u set failed_logins = 0, locked_until = null, last_login_at = now()
    where u.id = v_staff and u.tenant_id = p_tenant;
    insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at, ip, user_agent)
    values (p_tenant, 'staff', v_staff, p_token_hash, v_expires, p_ip, left(p_user_agent, 512))
    returning id into v_id;
  elsif v_actor = 'business' and v_account is not null then
    if not exists (select 1 from business_account a
                   where a.id = v_account and a.tenant_id = p_tenant
                     and a.status = 'active' and a.email_verified_at is not null) then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    update business_account a set failed_logins = 0, locked_until = null, last_login_at = now()
    where a.id = v_account and a.tenant_id = p_tenant;
    insert into app_session (tenant_id, actor_type, account_id, token_hash, expires_at, ip, user_agent)
    values (p_tenant, 'business', v_account, p_token_hash, v_expires, p_ip, left(p_user_agent, 512))
    returning id into v_id;
  else
    raise exception 'not_authenticated' using errcode = '42501';
  end if;

  return query select v_id, v_expires;
end $fn$;

create or replace function session_validate(p_tenant uuid, p_token_hash text)
returns table (session_id uuid, actor_type text, staff_id uuid, account_id uuid, staff_role text, display_name text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare v app_session%rowtype; v_role text; v_name text;
begin
  perform assert_session_tenant(p_tenant);

  select * into v from app_session s
  where s.tenant_id = p_tenant and s.token_hash = p_token_hash
    and s.revoked_at is null
    and s.expires_at > now()
    and coalesce(s.last_seen_at, s.issued_at) > now() - interval '30 minutes';
  if not found then return; end if;

  -- The person must still be allowed in: a suspension (or a delete) ends their sessions at once.
  if v.actor_type = 'staff' then
    select u.role, u.display_name into v_role, v_name from staff_user u
    where u.id = v.staff_id and u.tenant_id = p_tenant and u.status = 'active';
    if not found then return; end if;
  else
    select a.email::text into v_name from business_account a
    where a.id = v.account_id and a.tenant_id = p_tenant
      and a.status = 'active' and a.email_verified_at is not null;
    if not found then return; end if;
  end if;

  update app_session s set last_seen_at = now()
  where s.id = v.id and (s.last_seen_at is null or s.last_seen_at < now() - interval '1 minute');

  return query select v.id, v.actor_type, v.staff_id, v.account_id, v_role, v_name;
end $fn$;

create or replace function session_revoke(p_tenant uuid, p_token_hash text)
returns boolean
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_n bigint;
begin
  perform assert_session_tenant(p_tenant);
  update app_session s set revoked_at = now()
  where s.tenant_id = p_tenant and s.token_hash = p_token_hash and s.revoked_at is null;
  get diagnostics v_n = row_count;
  return v_n > 0;
end $fn$;

-- ---------------------------------------------------------------------------
-- Business sign-in: the twins of 007's begin_staff_login / record_staff_login_failure.
-- ---------------------------------------------------------------------------
create or replace function begin_business_login(p_tenant uuid, p_email citext)
returns void
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  -- 'business:' keeps this key space apart from staff's, so one email address on both sides
  -- does not make the two sign-ins queue behind each other.
  perform pg_advisory_xact_lock(hashtextextended('business:' || p_tenant::text || ':' || lower(p_email::text), 0));
end $fn$;

create or replace function record_business_login_failure(p_tenant uuid, p_account_id uuid)
returns timestamptz
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_email    citext;
  v_failures bigint;
  v_locked   timestamptz;
begin
  perform assert_session_tenant(p_tenant);

  select a.email into v_email from business_account a
  where a.id = p_account_id and a.tenant_id = p_tenant
  for update;
  if not found then return null; end if;

  select count(*) into v_failures from login_attempt l
  where l.tenant_id = p_tenant and l.actor_type = 'business'
    and l.email = v_email and not l.succeeded
    and l.attempted_at > now() - interval '15 minutes';

  update business_account a
  set failed_logins = a.failed_logins + 1,
      locked_until  = case when v_failures >= 10 and a.failed_logins + 1 >= 10
                           then now() + interval '15 minutes' else a.locked_until end
  where a.id = p_account_id and a.tenant_id = p_tenant
  returning a.locked_until into v_locked;

  return v_locked;
end $fn$;

-- ---------------------------------------------------------------------------
-- One-time tokens
-- ---------------------------------------------------------------------------
create or replace function token_issue(
  p_tenant uuid, p_purpose text, p_token_hash text,
  p_business_id uuid default null, p_email citext default null)
returns table (expires_at timestamptz, email citext)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare v_biz record; v_acct record; v_expires timestamptz := now() + interval '24 hours';
begin
  perform assert_session_tenant(p_tenant);
  if p_token_hash is null or p_token_hash !~ '^[0-9a-f]{64}$' then
    raise exception 'token_hash_invalid' using errcode = '22023';
  end if;

  if p_purpose = 'claim_invitation' then
    if app_actor_type() is distinct from 'staff' or app_staff() is null then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    select b.id, b.contact_email, b.account_id into v_biz from business b
    where b.id = p_business_id and b.tenant_id = p_tenant;
    if not found or v_biz.account_id is not null or v_biz.contact_email is null then
      raise exception 'claim_not_available' using errcode = '22023';
    end if;
    -- One outstanding invitation per business: a new one retires the old.
    update claim_token c set consumed_at = now()
    where c.tenant_id = p_tenant and c.business_id = v_biz.id and c.consumed_at is null;
    insert into claim_token (tenant_id, business_id, token_hash, expires_at)
    values (p_tenant, v_biz.id, p_token_hash, v_expires);
    return query select v_expires, v_biz.contact_email;

  elsif p_purpose = 'email_verification' then
    -- Anonymous resend. Whether anything was issued is visible only in the (empty or not) result,
    -- which the application never shows the caller.
    select a.id, a.email into v_acct from business_account a
    where a.tenant_id = p_tenant and a.email = p_email and a.email_verified_at is null and a.status = 'pending';
    if not found then return; end if;
    update auth_token t set consumed_at = now()
    where t.tenant_id = p_tenant and t.account_id = v_acct.id
      and t.purpose = 'email_verification' and t.consumed_at is null;
    insert into auth_token (tenant_id, purpose, account_id, email, token_hash, expires_at)
    values (p_tenant, 'email_verification', v_acct.id, v_acct.email, p_token_hash, v_expires);
    return query select v_expires, v_acct.email;

  else
    raise exception 'token_purpose_invalid' using errcode = '22023';
  end if;
end $fn$;

create or replace function token_consume(
  p_tenant uuid, p_purpose text, p_token_hash text, p_consume boolean default true)
returns table (business_id uuid, legal_name text, email citext, account_exists boolean)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare v_tok record; v_biz record; v_acct record;
begin
  perform assert_session_tenant(p_tenant);

  if p_purpose = 'claim_invitation' then
    select c.id, c.business_id into v_tok from claim_token c
    where c.tenant_id = p_tenant and c.token_hash = p_token_hash
      and c.consumed_at is null and c.expires_at > now()
    for update;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    select b.id, b.legal_name, b.contact_email into v_biz from business b
    where b.id = v_tok.business_id and b.tenant_id = p_tenant and b.account_id is null;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    if p_consume then
      update claim_token c set consumed_at = now() where c.id = v_tok.id;
    end if;
    return query select v_biz.id, v_biz.legal_name, v_biz.contact_email,
      exists (select 1 from business_account a where a.tenant_id = p_tenant and a.email = v_biz.contact_email);

  elsif p_purpose = 'email_verification' then
    select t.id, t.account_id into v_tok from auth_token t
    where t.tenant_id = p_tenant and t.purpose = 'email_verification' and t.token_hash = p_token_hash
      and t.consumed_at is null and t.expires_at > now()
    for update;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    select a.id, a.email into v_acct from business_account a
    where a.id = v_tok.account_id and a.tenant_id = p_tenant for update;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    if p_consume then
      update auth_token t set consumed_at = now() where t.id = v_tok.id;
      update business_account a
      set email_verified_at = coalesce(a.email_verified_at, now()),
          status = case when a.status = 'pending' then 'active' else a.status end
      where a.id = v_acct.id and a.tenant_id = p_tenant;
    end if;
    return query select null::uuid, null::text, v_acct.email, true;

  else
    raise exception 'token_purpose_invalid' using errcode = '22023';
  end if;
end $fn$;

create or replace function register_business_account(p_tenant uuid, p_token_hash text, p_password_hash text)
returns uuid
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_tok record; v_biz record; v_id uuid;
begin
  perform assert_session_tenant(p_tenant);
  if p_password_hash is null or p_password_hash not like '$argon2id$%' then
    raise exception 'password_hash_invalid' using errcode = '22023';
  end if;

  select c.id, c.business_id into v_tok from claim_token c
  where c.tenant_id = p_tenant and c.token_hash = p_token_hash
    and c.consumed_at is null and c.expires_at > now()
  for update;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  select b.contact_email into v_biz from business b
  where b.id = v_tok.business_id and b.tenant_id = p_tenant
    and b.account_id is null and b.contact_email is not null;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  begin
    insert into business_account (tenant_id, email, password_hash, status, email_verified_at, password_changed_at)
    values (p_tenant, v_biz.contact_email, p_password_hash, 'active', now(), now())
    returning id into v_id;
  exception when unique_violation then
    raise exception 'account_exists' using errcode = '22023';
  end;
  return v_id;
end $fn$;

-- ---------------------------------------------------------------------------
-- Ownership, grants, wait bound
-- ---------------------------------------------------------------------------
do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'session_create(uuid, text, inet, text)'::regprocedure,
    'session_validate(uuid, text)'::regprocedure,
    'session_revoke(uuid, text)'::regprocedure,
    'begin_business_login(uuid, citext)'::regprocedure,
    'record_business_login_failure(uuid, uuid)'::regprocedure,
    'token_issue(uuid, text, text, uuid, citext)'::regprocedure,
    'token_consume(uuid, text, text, boolean)'::regprocedure,
    'register_business_account(uuid, text, text)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('alter function %s set search_path = pg_catalog, public, pg_temp', f);
    execute format('revoke all on function %s from public', f);
    execute format('grant execute on function %s to portico_app', f);
  end loop;
end $r$;

alter function begin_business_login(uuid, citext) set lock_timeout = '3s';

commit;
