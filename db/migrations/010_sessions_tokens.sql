-- Portico 010: server-side sessions, one-time tokens and business sign-in, all through narrow
-- security-definer functions owned by portico_definer (008). (009 belongs to another workstream.)
--
-- Why functions and not policies: sign-in, session resumption and claim all run BEFORE the
-- caller is an authenticated actor, which is the bootstrap deadlock of docs/NOTES.md again
-- (sessions, staff_user, business_account, claim_token are staff-only or tenant-only under RLS).
-- Each function below does one thing, asserts the session tenant, pins search_path in its own
-- definition, and takes the caller's IDENTITY from the verified session context the application
-- set after it verified a credential (app.actor_type, app.staff_id, app.account_id), never from a
-- parameter.
--
-- WHAT portico_app CAN AND CANNOT DO WITH THE TABLES THESE FUNCTIONS OWN
--   003 granted portico_app select, insert and update on app_session, auth_token and login_attempt,
--   guarded only by a `staff_only` policy that reads app.actor_type, a setting the application role can
--   set for itself. So an injection-grade compromise of the application role could MINT a session for any
--   staff id by inserting into app_session. 010 therefore REVOKES insert, update and delete on those three
--   tables from portico_app. It keeps SELECT, still under the staff_only policy. Every write goes through
--   a definer function: session_create / session_validate / session_revoke / session_revoke_all,
--   token_issue / token_consume / register_business_account, record_login_attempt (005).
--
--   session_create(tenant, token_hash, ip, user_agent, replace_hash)
--       Issues a session for the actor already established in the transaction. The token itself never
--       reaches the database, only its SHA-256 (hex). It refuses a locked or inactive person (a lockout
--       must not be defeated and cleared by a sign-in), resets the sign-in counters, optionally revokes the
--       session the browser presented (replace_hash), and audits.
--   session_validate(tenant, token_hash)
--       Resolves a cookie to an actor, enforcing revocation, an 8 h absolute lifetime, a 30 min idle
--       timeout, that the person is STILL active, and that the session was issued after the person's last
--       password change (a password change ends every older session).
--   session_revoke(tenant, token_hash) / session_revoke_all(tenant, except_hash)
--       Logout, and "sign out everywhere" for the context actor. Revocation takes effect on the very next
--       request. Both audit.
--   begin_business_login / record_business_login_failure
--       The business twins of 007's pair: a per-account advisory lock (3 s wait, then 55P03) and a
--       failure counter that counts login_attempt rows itself.
--   token_issue(tenant, purpose, token_hash, business_id, email)
--       'claim_invitation' (staff reviewer or above; ONE open token per business, 24 h; stores the
--       recipient email it was issued for) and 'email_verification' (anonymous resend; reveals nothing
--       about whether an account exists). Audits.
--   token_consume(tenant, purpose, token_hash, consume)
--       Looks a token up (consume := false: the claim page's confirmation) or burns it. An unknown,
--       expired, used, wrong-tenant or email-mismatched token are the same error. Consuming an
--       email_verification token verifies the account.
--   register_business_account(tenant, claim_token_hash, password_hash)
--       Creates the business account for the invited contact email, and ONLY through a valid claim token
--       (it proves control of that mailbox, so the account is created verified). It does not consume the
--       token: claim_business does that, in the same transaction, so a failed bind leaves no account
--       behind. Audits.
--   claim_business(tenant, token_hash)
--       Replaced here (008 defined it): in addition to 008's checks it requires the token's recipient email
--       to equal the business's CURRENT contact email AND the session account's email, so a leaked link, or a
--       link that outlived an email change, cannot bind the business to the wrong account.
--   invalidate_claim_tokens_on_email_change()
--       A trigger on business: when contact_email changes, every outstanding claim token for that
--       business is burned. (It is a definer function because the person changing the email may be a
--       business actor, who cannot touch claim_token.)
--
-- CLAIM TOKEN INTEGRITY. claim_token gains recipient_email. A token with no recipient (nothing issued by
-- this migration's token_issue) is not honoured by any function here. Constraints added: token hashes are
-- 64 lowercase hex characters on claim_token, auth_token and app_session; a token expires after it was
-- created; at most one OPEN claim token per business and one open auth_token per (account, purpose).
--
-- The application sets the actor settings only after a verification (password, or claim token), and runs
-- session_create and claim_business in the same transaction as that verification. From then on
-- app.actor_type, app.account_id and app.staff_id come ONLY from a validated app_session row
-- (SessionContextMiddleware); a cookie, header or body can never name them.
--
-- KNOWN RESIDUAL (not fixed here, recorded so nobody assumes otherwise): 005's audit_append policy trusts
-- app.actor_type and app.account_id for portico_app, and portico_app can set them with set_config in any
-- statement it can run. The definer functions are protected against that (their restrictive policies bound
-- the audit rows they write, and they derive identity from app.* only after the application has verified
-- it), and portico_app can no longer write sessions or tokens, but a SQL-injection-grade compromise of the
-- application role could still forge an AUDIT row's actor. Closing it needs the application to stop being
-- able to set those settings (a signed context, or a definer-only setter), which is a later slice.
--
-- ORDERING. 010 must run after 008 (it needs portico_definer and 008's grants). Re-running 008 ALONE after
-- 010 wipes 010's grants (008 starts with `revoke all ... from portico_definer`), so the migration loop in
-- filename order is the only supported way to apply these files; 010 re-grants everything it needs on every
-- run.
--
-- ROLLBACK: db/rollback/010_down.sql (roll back 010 before 009, and 009 before 008).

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

-- The login-only role. NOLOGIN here, exactly as 002 creates portico_app: setup.sh grants LOGIN from
-- PORTICO_AUTH_PASSWORD. It has no table, column or sequence privilege of any kind (it reaches data only
-- through definer functions) and it is the ONLY role that can execute session_create and token_issue.
do $r$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_auth') then
    create role portico_auth nologin nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
  end if;
end $r$;
grant usage on schema public to portico_auth;
revoke all on all tables    in schema public from portico_auth;
revoke all on all sequences in schema public from portico_auth;

-- The staff id the application established after verifying a staff member (set with app.actor_type).
create or replace function app_staff() returns uuid
language sql stable as $$
  select nullif(current_setting('app.staff_id', true), '')::uuid
$$;

-- ---------------------------------------------------------------------------
-- 1. The application role no longer writes sessions, tokens or login attempts.
-- ---------------------------------------------------------------------------
revoke insert, update, delete on app_session, auth_token, login_attempt, claim_token from portico_app;
-- Accounts exist only through register_business_account, and change only through the definer functions
-- (the application issues no direct write to business_account; it only reads its own row).
revoke insert, update, delete on business_account from portico_app;

-- ---------------------------------------------------------------------------
-- 2. Schema: recipient email, integrity constraints, indexes.
-- ---------------------------------------------------------------------------
alter table claim_token add column if not exists recipient_email citext;

do $r$
declare c record;
begin
  for c in select * from (values
    ('claim_token', 'claim_token_hash_hex',        $c$token_hash ~ '^[0-9a-f]{64}$'$c$),
    ('auth_token',  'auth_token_hash_hex',         $c$token_hash ~ '^[0-9a-f]{64}$'$c$),
    ('app_session', 'app_session_hash_hex',        $c$token_hash ~ '^[0-9a-f]{64}$'$c$),
    ('claim_token', 'claim_token_expiry_after_created', 'expires_at > created_at'),
    ('auth_token',  'auth_token_expiry_after_created',  'expires_at > created_at'),
    ('app_session', 'app_session_expiry_after_issued',  'expires_at > issued_at')
  ) as v(tbl, name, expr)
  loop
    if not exists (select 1 from pg_constraint where conname = c.name
                   and conrelid = format('public.%I', c.tbl)::regclass) then
      execute format('alter table %I add constraint %I check (%s)', c.tbl, c.name, c.expr);
    end if;
  end loop;
end $r$;

create unique index if not exists claim_token_one_open_per_business
  on claim_token (business_id) where consumed_at is null;
create unique index if not exists auth_token_one_open_per_account_purpose
  on auth_token (account_id, purpose) where consumed_at is null and account_id is not null;
create index if not exists app_session_expires_idx on app_session (expires_at);
create index if not exists login_attempt_attempted_idx on login_attempt (attempted_at);

-- ---------------------------------------------------------------------------
-- 3. Privileges for portico_definer, on top of 008's (008 starts from nothing, so it must run before
--    this file; this file re-grants on every run). Column level wherever a function writes only some columns.
-- ---------------------------------------------------------------------------
grant execute on function app_staff() to portico_definer;

grant insert                                               on app_session      to portico_definer;  -- session_create
grant update (revoked_at, last_seen_at)                    on app_session      to portico_definer;  -- session_revoke, session_revoke_all, session_validate, session_create
grant insert                                               on business_account to portico_definer;  -- register_business_account
grant update (failed_logins, locked_until, last_login_at, email_verified_at, status)
                                                           on business_account to portico_definer;  -- session_create, record_business_login_failure, token_consume
grant update (last_login_at)                               on staff_user       to portico_definer;  -- session_create
grant insert                                               on claim_token      to portico_definer;  -- token_issue
grant select, insert                                       on auth_token       to portico_definer;  -- token_issue, token_consume
grant update (consumed_at)                                 on auth_token       to portico_definer;  -- token_issue, token_consume

-- Policies for portico_definer on the tables above: tenant-bound, one per command.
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
               where schemaname = 'public' and tablename = p.tbl and policyname = 'definer_' || p.cmd
                 and (cmd <> upper(p.cmd) or permissive <> 'PERMISSIVE')) then
      raise exception 'policy % on % exists with a different command or kind; drop it and re-run (it cannot be altered into shape)',
        'definer_' || p.cmd, p.tbl;
    end if;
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
-- 4. Sessions
-- ---------------------------------------------------------------------------
create or replace function session_create(
  p_tenant uuid, p_token_hash text, p_ip inet, p_user_agent text, p_replace_hash text default null)
returns table (session_id uuid, expires_at timestamptz)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_actor   text        := app_actor_type();
  v_staff   uuid        := app_staff();
  v_account uuid        := app_account();
  v_locked  timestamptz;
  v_id      uuid;
  v_expires timestamptz := now() + interval '8 hours';
begin
  perform assert_session_tenant(p_tenant);
  if p_token_hash is null or p_token_hash !~ '^[0-9a-f]{64}$' then
    raise exception 'session_token_invalid' using errcode = '22023';
  end if;

  if v_actor = 'staff' and v_staff is not null then
    select u.locked_until into v_locked from staff_user u
    where u.id = v_staff and u.tenant_id = p_tenant and u.status = 'active';
    -- Inactive, unknown, or LOCKED: a sign-in must not defeat (and then clear) a lockout.
    if not found or v_locked > now() then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    if p_replace_hash is not null then
      update app_session s set revoked_at = now()
      where s.tenant_id = p_tenant and s.token_hash = p_replace_hash and s.revoked_at is null;
    end if;
    update staff_user u set failed_logins = 0, locked_until = null, last_login_at = now()
    where u.id = v_staff and u.tenant_id = p_tenant;
    insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at, ip, user_agent)
    values (p_tenant, 'staff', v_staff, p_token_hash, v_expires, p_ip, left(p_user_agent, 512))
    returning id into v_id;
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip, user_agent)
    values (p_tenant, 'system', 'auth.session_created', 'app_session', v_id,
            jsonb_build_object('actor_type', 'staff', 'staff_id', v_staff), p_ip, left(p_user_agent, 512));
  elsif v_actor = 'business' and v_account is not null then
    select a.locked_until into v_locked from business_account a
    where a.id = v_account and a.tenant_id = p_tenant
      and a.status = 'active' and a.email_verified_at is not null;
    if not found or v_locked > now() then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    if p_replace_hash is not null then
      update app_session s set revoked_at = now()
      where s.tenant_id = p_tenant and s.token_hash = p_replace_hash and s.revoked_at is null;
    end if;
    update business_account a set failed_logins = 0, locked_until = null, last_login_at = now()
    where a.id = v_account and a.tenant_id = p_tenant;
    insert into app_session (tenant_id, actor_type, account_id, token_hash, expires_at, ip, user_agent)
    values (p_tenant, 'business', v_account, p_token_hash, v_expires, p_ip, left(p_user_agent, 512))
    returning id into v_id;
    insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after, ip, user_agent)
    values (p_tenant, 'business', v_account, 'auth.session_created', 'app_session', v_id,
            jsonb_build_object('actor_type', 'business', 'account_id', v_account), p_ip, left(p_user_agent, 512));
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

  -- The person must still be allowed in, and the session must postdate their last password change: a
  -- suspension, a demotion or a password change takes effect on the very next request.
  if v.actor_type = 'staff' then
    select u.role, u.display_name into v_role, v_name from staff_user u
    where u.id = v.staff_id and u.tenant_id = p_tenant and u.status = 'active'
      and v.issued_at >= coalesce(u.password_changed_at, '-infinity'::timestamptz);
    if not found then return; end if;
  else
    select a.email::text into v_name from business_account a
    where a.id = v.account_id and a.tenant_id = p_tenant
      and a.status = 'active' and a.email_verified_at is not null
      and v.issued_at >= coalesce(a.password_changed_at, '-infinity'::timestamptz);
    if not found then return; end if;
  end if;

  update app_session s set last_seen_at = now()
  where s.id = v.id and (s.last_seen_at is null or s.last_seen_at < now() - interval '1 minute');

  return query select v.id, v.actor_type, v.staff_id, v.account_id, v_role, v_name;
end $fn$;

create or replace function session_revoke(p_tenant uuid, p_token_hash text)
returns boolean
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_id uuid; v_type text; v_staff uuid; v_acct uuid;
begin
  perform assert_session_tenant(p_tenant);
  update app_session s set revoked_at = now()
  where s.tenant_id = p_tenant and s.token_hash = p_token_hash and s.revoked_at is null
  returning s.id, s.actor_type, s.staff_id, s.account_id into v_id, v_type, v_staff, v_acct;
  if not found then return false; end if;

  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
  values (p_tenant, 'system', 'auth.session_revoked', 'app_session', v_id,
          jsonb_strip_nulls(jsonb_build_object('actor_type', v_type, 'staff_id', v_staff, 'account_id', v_acct)));
  return true;
end $fn$;

-- "Sign out everywhere" for the actor in the verified context (never a parameter), optionally sparing
-- the session in use. Returns how many sessions were revoked.
create or replace function session_revoke_all(p_tenant uuid, p_except_hash text default null)
returns bigint
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_actor text := app_actor_type(); v_staff uuid := app_staff(); v_account uuid := app_account(); v_n bigint;
begin
  perform assert_session_tenant(p_tenant);
  if v_actor = 'staff' and v_staff is not null then
    update app_session s set revoked_at = now()
    where s.tenant_id = p_tenant and s.staff_id = v_staff and s.revoked_at is null
      and (p_except_hash is null or s.token_hash <> p_except_hash);
  elsif v_actor = 'business' and v_account is not null then
    update app_session s set revoked_at = now()
    where s.tenant_id = p_tenant and s.account_id = v_account and s.revoked_at is null
      and (p_except_hash is null or s.token_hash <> p_except_hash);
  else
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  get diagnostics v_n = row_count;

  if v_n > 0 then
    insert into audit_event (tenant_id, actor_type, action, entity_type, after)
    values (p_tenant, 'system', 'auth.session_revoked', 'app_session',
            jsonb_strip_nulls(jsonb_build_object('scope', 'all', 'count', v_n, 'actor_type', v_actor,
                                                 'staff_id', v_staff, 'account_id', v_account)));
  end if;
  return v_n;
end $fn$;

-- ---------------------------------------------------------------------------
-- 5. Business sign-in: the twins of 007's begin_staff_login / record_staff_login_failure.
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
-- 6. One-time tokens
-- ---------------------------------------------------------------------------
create or replace function token_issue(
  p_tenant uuid, p_purpose text, p_token_hash text,
  p_business_id uuid default null, p_email citext default null)
returns table (expires_at timestamptz, email citext)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare v_biz record; v_acct record; v_role text; v_id uuid; v_expires timestamptz := now() + interval '24 hours';
begin
  perform assert_session_tenant(p_tenant);
  if p_token_hash is null or p_token_hash !~ '^[0-9a-f]{64}$' then
    raise exception 'token_hash_invalid' using errcode = '22023';
  end if;

  if p_purpose = 'claim_invitation' then
    -- The inviting staff member comes from the verified context, must exist and be active in this
    -- tenant, and must be a reviewer or above (the endpoint may be stricter, never looser).
    if app_actor_type() is distinct from 'staff' or app_staff() is null then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    select u.role into v_role from staff_user u
    where u.id = app_staff() and u.tenant_id = p_tenant and u.status = 'active';
    if not found then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    if v_role not in ('staff_reviewer', 'staff_admin') then
      raise exception 'insufficient_role' using errcode = '42501';
    end if;

    select b.id, b.contact_email, b.account_id into v_biz from business b
    where b.id = p_business_id and b.tenant_id = p_tenant;
    if not found or v_biz.account_id is not null or v_biz.contact_email is null then
      raise exception 'claim_not_available' using errcode = '22023';
    end if;
    -- One outstanding invitation per business: a new one retires the old.
    update claim_token c set consumed_at = now()
    where c.tenant_id = p_tenant and c.business_id = v_biz.id and c.consumed_at is null;
    insert into claim_token (tenant_id, business_id, token_hash, recipient_email, expires_at)
    values (p_tenant, v_biz.id, p_token_hash, v_biz.contact_email, v_expires);
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'claim.invited', 'business', v_biz.id,
            jsonb_build_object('invited_by_staff_id', app_staff(), 'expires_at', v_expires,
                               'recipient_email_hash', encode(digest(lower(v_biz.contact_email::text), 'sha256'), 'hex')));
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
    values (p_tenant, 'email_verification', v_acct.id, v_acct.email, p_token_hash, v_expires)
    returning id into v_id;
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'auth.email_verification_sent', 'business_account', v_acct.id,
            jsonb_build_object('expires_at', v_expires));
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
    select c.id, c.business_id, c.recipient_email into v_tok from claim_token c
    where c.tenant_id = p_tenant and c.token_hash = p_token_hash
      and c.consumed_at is null and c.expires_at > now()
    for update;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    select b.id, b.legal_name, b.contact_email into v_biz from business b
    where b.id = v_tok.business_id and b.tenant_id = p_tenant and b.account_id is null;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    -- The invitation is for an address; if the record's address is not that address (changed since, or never
    -- recorded), the link is dead.
    if v_tok.recipient_email is null or v_tok.recipient_email is distinct from v_biz.contact_email then
      raise exception 'token_invalid' using errcode = '22023';
    end if;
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

  select c.id, c.business_id, c.recipient_email into v_tok from claim_token c
  where c.tenant_id = p_tenant and c.token_hash = p_token_hash
    and c.consumed_at is null and c.expires_at > now()
  for update;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  select b.contact_email into v_biz from business b
  where b.id = v_tok.business_id and b.tenant_id = p_tenant
    and b.account_id is null and b.contact_email is not null;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
  if v_tok.recipient_email is null or v_tok.recipient_email is distinct from v_biz.contact_email then
    raise exception 'token_invalid' using errcode = '22023';
  end if;

  begin
    insert into business_account (tenant_id, email, password_hash, status, email_verified_at, password_changed_at)
    values (p_tenant, v_biz.contact_email, p_password_hash, 'active', now(), now())
    returning id into v_id;
  exception when unique_violation then
    raise exception 'account_exists' using errcode = '22023';
  end;

  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
  values (p_tenant, 'system', 'business_account.created', 'business_account', v_id,
          jsonb_build_object('via', 'claim_invitation', 'business_id', v_tok.business_id));
  return v_id;
end $fn$;

-- ---------------------------------------------------------------------------
-- 7. claim_business, replaced (008 defined it): adds the email binding.
-- ---------------------------------------------------------------------------
create or replace function claim_business(p_tenant uuid, p_token_hash text)
returns table (business_id uuid, legal_name text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_account uuid := app_account(); v_acct_email citext; v_token record; v_biz record;
begin
  perform assert_session_tenant(p_tenant);

  if v_account is null or app_actor_type() is distinct from 'business' then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  select a.email into v_acct_email from business_account a
  where a.id = v_account and a.tenant_id = p_tenant
    and a.status = 'active' and a.email_verified_at is not null;
  if not found then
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

  -- The invitation was issued to ONE address. It binds only if that address is still the record's, and
  -- only for the account that owns that address: a leaked link in another signed-in person's hands, and a
  -- link that outlived an email change, are the same dead token.
  if v_token.recipient_email is null
     or v_token.recipient_email is distinct from v_biz.contact_email
     or v_acct_email is distinct from v_token.recipient_email then
    raise exception 'claim_token_invalid' using errcode = '22023';
  end if;

  update business set account_id = v_account where id = v_biz.id;
  update claim_token set consumed_at = now() where id = v_token.id;

  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'business', v_account, 'claim.consumed', 'business', v_biz.id,
          jsonb_build_object('account_id', v_account));

  return query select v_biz.id, v_biz.legal_name;
end $fn$;

-- ---------------------------------------------------------------------------
-- 8. A business's contact email changed: every outstanding claim token for it is burned.
-- ---------------------------------------------------------------------------
create or replace function invalidate_claim_tokens_on_email_change()
returns trigger
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  if new.contact_email is distinct from old.contact_email then
    update claim_token c set consumed_at = now()
    where c.business_id = new.id and c.tenant_id = new.tenant_id and c.consumed_at is null;
  end if;
  return new;
end $fn$;

do $r$
begin
  if not exists (select 1 from pg_trigger where tgname = 'business_claim_invalidate'
                 and tgrelid = 'public.business'::regclass) then
    create trigger business_claim_invalidate after update of contact_email on business
      for each row execute function invalidate_claim_tokens_on_email_change();
  end if;
end $r$;

-- ---------------------------------------------------------------------------
-- 9. Ownership, grants, wait bound
-- ---------------------------------------------------------------------------
do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'session_create(uuid, text, inet, text, text)'::regprocedure,
    'session_validate(uuid, text)'::regprocedure,
    'session_revoke(uuid, text)'::regprocedure,
    'session_revoke_all(uuid, text)'::regprocedure,
    'begin_business_login(uuid, citext)'::regprocedure,
    'record_business_login_failure(uuid, uuid)'::regprocedure,
    'token_issue(uuid, text, text, uuid, citext)'::regprocedure,
    'token_consume(uuid, text, text, boolean)'::regprocedure,
    'register_business_account(uuid, text, text)'::regprocedure,
    'claim_business(uuid, text)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('alter function %s set search_path = pg_catalog, public, pg_temp', f);
    execute format('revoke all on function %s from public', f);
  end loop;
end $r$;

-- EXECUTE, per login role, for EVERY definer function in public. Each role gets exactly what the code on
-- its own connection calls, so a SQL-injection-grade compromise of the request path (portico_app) cannot reach
-- the account-creating, lockout-capable, enumeration-capable or session-minting paths:
--   portico_app  - the request path: session_validate (middleware), session_revoke (logout), session_revoke_all,
--                  record_auth_event (logout audit), resolve_tenant, and the public form functions.
--   portico_auth - sign-in and claim, on the AuthDb connection: session_create, token_issue, token_consume,
--                  register_business_account, claim_business, begin_*_login, resolve_*_login,
--                  record_*_login_failure, record_login_attempt, plus session_validate (the pre-MFA and invite
--                  endpoints establish an actor from a session on their OWN connection) and record_auth_event.
--   neither      - resolve_session (005, unused since sessions are validated by session_validate) and the trigger function.
-- db/rollback/010_down.sql puts 005-009's grants back. DbRoleGuard and sessions_010 pin the same two lists.
do $r$
declare
  p record;
  app_fns  constant text[] := array[
    'get_active_form(uuid,text)', 'issue_upload_intent(uuid,text,bigint,text)', 'list_active_forms(uuid)',
    'public_submit(uuid,text,jsonb,jsonb,text[],text,inet)', 'record_auth_event(uuid,text,citext,inet,jsonb)',
    'resolve_tenant(text)', 'session_revoke(uuid,text)', 'session_revoke_all(uuid,text)', 'session_validate(uuid,text)'];
  auth_fns constant text[] := array[
    'begin_business_login(uuid,citext)', 'begin_staff_login(uuid,citext)', 'claim_business(uuid,text)',
    'record_auth_event(uuid,text,citext,inet,jsonb)', 'record_business_login_failure(uuid,uuid)',
    'record_login_attempt(uuid,text,citext,boolean,inet)', 'record_staff_login_failure(uuid,uuid)',
    'register_business_account(uuid,text,text)', 'resolve_business_login(uuid,citext)', 'resolve_staff_login(uuid,citext)',
    'session_create(uuid,text,inet,text,text)', 'session_validate(uuid,text)', 'token_consume(uuid,text,text,boolean)',
    'token_issue(uuid,text,text,uuid,citext)'];
  f text;
begin
  -- A name in either list that does not exist is a typo or a dropped function: refuse, do not skip.
  foreach f in array app_fns || auth_fns loop
    if to_regprocedure(f) is null then raise exception '010: % is in a role EXECUTE list but does not exist', f; end if;
  end loop;

  for p in
    select pr.oid, pr.oid::regprocedure::text as sig
    from pg_proc pr join pg_namespace n on n.oid = pr.pronamespace
    where n.nspname = 'public' and pr.prosecdef
  loop
    execute format('revoke all on function %s from public', p.oid::regprocedure);
    if p.sig = any (app_fns)  then execute format('grant execute on function %s to portico_app', p.oid::regprocedure);
                              else execute format('revoke execute on function %s from portico_app', p.oid::regprocedure); end if;
    if p.sig = any (auth_fns) then execute format('grant execute on function %s to portico_auth', p.oid::regprocedure);
                              else execute format('revoke execute on function %s from portico_auth', p.oid::regprocedure); end if;
  end loop;
end $r$;

-- The trigger function is owned by the definer too, executable by nobody directly.
alter function invalidate_claim_tokens_on_email_change() owner to portico_definer;
alter function invalidate_claim_tokens_on_email_change() set search_path = pg_catalog, public, pg_temp;
revoke all on function invalidate_claim_tokens_on_email_change() from public;

alter function begin_business_login(uuid, citext) set lock_timeout = '3s';

commit;
