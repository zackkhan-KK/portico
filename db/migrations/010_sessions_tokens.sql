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
-- TWO LOGIN ROLES, AND WHAT EACH CAN AND CANNOT DO
--   portico_app  the request path. Reads under row-level security, validates and revokes sessions, serves the
--                public forms. It can NOT write app_session, auth_token, login_attempt, claim_token or
--                business_account (010 revokes insert, update and delete on all five; SELECT stays, under the
--                staff_only and tenant policies), and it can NOT execute session_create, token_issue,
--                register_business_account, claim_business, token_consume or any login-lockout function.
--   portico_auth NEW, login-only, created here NOLOGIN (setup.sh grants LOGIN from PORTICO_AUTH_PASSWORD, as for
--                portico_app). It has NO table, column or sequence privilege at all: it reaches data only through
--                the 14 definer functions it may execute (pinned in sessions_010 [E3] and in DbRoleGuard). It is the
--                ONLY role that can execute session_create and token_issue. The API uses it for sign-in and claim
--                (one connection, ConnectionStrings:Auth, one transaction per request: AuthDb).
--   Why: portico_app can set app.actor_type / app.staff_id / app.account_id for itself (the middleware does, from a
--   validated session). With session_create and token_issue executable by portico_app, a compromise of the request
--   path could set a staff identity and MINT a session or a claim link with no password, TOTP or reviewer. Now that
--   needs the portico_auth credentials.
--   RESIDUAL, STATED HONESTLY (the mint threat is REDUCED, NOT CLOSED): any process that holds the portico_auth
--   credentials can still set an identity and call session_create. The wider baseline, that row-level security
--   trusts identity settings the application role can set for itself for ordinary reads and writes, is unchanged
--   (a signed session context is a later, owner-level design change; see PILOT-READINESS).
--
--   session_create(tenant, token_hash, ip, user_agent, replace_hash)
--       portico_auth ONLY. Issues a session for the actor already established in the transaction. The token
--       itself never reaches the database, only its SHA-256 (hex). It refuses a locked or inactive person (a
--       lockout must not be defeated and cleared by a sign-in), resets the sign-in counters, optionally revokes
--       the session the browser presented (replace_hash; only if it is THIS person's, and audited), and writes
--       auth.login_succeeded itself, as that actor with actor_id set, in the same transaction.
--   session_validate(tenant, token_hash)
--       Resolves a cookie to an actor, enforcing revocation, an 8 h absolute lifetime, a 30 min idle
--       timeout, that the person is STILL active, and that the session was issued after the person's last
--       password change (a password change ends every older session).
--   session_revoke(tenant, token_hash) / session_revoke_all(tenant, except_hash)
--       Logout, and "sign out everywhere", both scoped to the actor in the verified context (another person's
--       token in the same tenant, a business context presenting a staff token, an anonymous caller: nothing is
--       revoked). Revocation takes effect on the very next request. Both audit.
--   begin_business_login / record_business_login_failure
--       The business twins of 007's pair: a per-account advisory lock (3 s wait, then 55P03) and a
--       failure counter that counts login_attempt rows itself, and audits auth.locked when it newly locks.
--   token_issue(tenant, purpose, token_hash, business_id, email)
--       portico_auth ONLY. 'claim_invitation' (staff reviewer or above; ONE open token per business, 24 h; the
--       business row is locked first; stores the recipient email it was issued for) and 'email_verification'
--       (anonymous resend; reveals nothing about whether an account exists). Returns what the mailer needs from
--       the row it locked (token id, expiry, bound address, legal name), so the address mailed is the address
--       bound. Audits.
--   token_consume(tenant, purpose, token_hash, consume)
--       Looks a token up (consume := false: the claim page's confirmation) or burns it. An unknown,
--       expired, used, wrong-tenant or email-mismatched token are the same error. Consuming an
--       email_verification token verifies the account and audits auth.email_verified.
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
-- created, and a claim token lives at most 72 h (the endpoint issues 24 h); at most one OPEN claim token per
-- business and one open auth_token per (account, purpose). Lock order is business, then token, everywhere
-- (token_issue, claim_business, register_business_account, the email-change trigger), so concurrent invitations
-- and claims queue instead of deadlocking.
--
-- A CLAIM LINK IS A BEARER CREDENTIAL. Whoever holds the link controls, for its lifetime, the claim of that
-- business and the account creation for the invited address: possession equals mailbox control. The API serves
-- the claim pages with Referrer-Policy: no-referrer and Cache-Control: no-store, never logs the token, and caps
-- its life. A second verification step after registration (so a leaked link alone is not enough) is DEFERRED.
--
-- The application sets the actor settings (on the portico_auth connection) only after a verification (password
-- AND TOTP, or a claim token), and runs session_create and claim_business in the same transaction as that
-- verification. From then on app.actor_type, app.account_id and app.staff_id come ONLY from a validated
-- app_session row (SessionContextMiddleware); a cookie, header or body can never name them.
--
-- AUDIT ATTRIBUTION. A 'staff' audit row, from the application OR from a definer function, must name the staff
-- member the verified context names (005's audit_append and 008's definer policy are both replaced here); a
-- 'business' row must name the context's account. The sign-in itself (auth.login_succeeded), a replaced session
-- (auth.session_revoked), a new lock (auth.locked) and a verified address (auth.email_verified) are audited INSIDE
-- the function that did the work, in its transaction.
--
-- ALSO CLOSED (round 3): portico_app cannot write staff_user (an injection could otherwise have rewritten an administrator's
-- password hash and MFA secret, or its own role, and then signed in normally), cannot write business.account_id (the claim
-- itself: only claim_business writes it), and cannot call record_auth_event (it has record_app_auth_event, auth.logout only).
-- portico_auth is normalised to an unprivileged role whenever 010 runs, whatever it was before.
--
-- KNOWN RESIDUALS (recorded so nobody assumes otherwise):
--   * The API PROCESS holds both connection strings. The split protects against an injection in the request path; it does not
--     protect against code execution in the API itself, which can use either. Owner risk acceptance (PILOT-READINESS gap 17).
--   * DB-LOCKOUT VICTIM DoS: ten failures lock an account for 15 minutes, so anyone who knows an address can keep its owner
--     out. Accepted for the demo; the per-email limiter and the lockout are the only brakes.
--   * ATTRIBUTION IS CONTEXT-BOUND, NOT PROOF: app_staff() reads a setting the request-path role can set. "A staff audit row
--     cannot name a different staff member than the context" is what is enforced, not "this staff member did it".
--   * THE EMAIL-CHANGE TRIGGER needs app.tenant_id set (it raises tenant_mismatch under any other tenant's context, instead of
--     silently burning nothing). A maintenance script that edits business.contact_email must set it first.
--   * Anything that holds the portico_auth credentials can set an identity and mint a session. The role split
--     reduces the blast radius of a request-path compromise; it does not remove the capability.
--   * The remaining baseline: row-level security trusts identity settings that the application role can set for
--     itself, for ordinary reads and writes (not for the writes of sessions, tokens and accounts any more). Closing
--     it needs a signed session context, an owner-level design change after the demo.
--   * TIMING IS REDUCED, NOT CLOSED. A locked account, an unknown address and a wrong password now run the same
--     database calls (record_login_attempt, the audit row, record_*_login_failure), and the unknown address takes the
--     same statement shapes against a random id. Row counts, lock waits and cache state still differ measurably
--     between the paths; do not describe sign-in as constant-time.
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
    begin
      create role portico_auth nologin nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
    exception when duplicate_object then
      null;   -- another database migrating at the same moment created it between the check and here: the normalising block below handles it
    end;
  end if;
end $r$;
-- A role outlives databases, so portico_auth may already exist in this cluster with attributes it must not have (left by an
-- earlier database, an experiment, or a hand-made role of the same name). Whatever it was, it ends up unprivileged. LOGIN is
-- left as the environment set it (setup.sh grants it from PORTICO_AUTH_PASSWORD).
-- Only when something is actually wrong: ALTER ROLE writes the cluster-wide catalog, and two databases migrating at once would
-- otherwise collide on it ("tuple concurrently updated") for no reason.
do $r$
begin
  if exists (select 1 from pg_roles where rolname = 'portico_auth'
             and (rolsuper or rolbypassrls or rolcreaterole or rolcreatedb or rolreplication)) then
    alter role portico_auth nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
  end if;
end $r$;
-- ... and it is a member of NO role: a membership would hand it that role's privileges (pg_read_all_data, a table owner, the
-- definer). Every one is revoked, again only when there is one to revoke.
do $r$
declare m record;
begin
  for m in select r.rolname from pg_auth_members am join pg_roles r on r.oid = am.roleid where am.member = 'portico_auth'::regrole loop
    execute format('revoke %I from portico_auth', m.rolname);
  end loop;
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
-- Staff members are never written by the request path. 002 granted portico_app insert, update and delete here, which
-- let an injection that sets a staff identity for itself rewrite an administrator's password hash and MFA secret, or
-- raise its own role, and then SIGN IN normally: a login made by data rather than minted by a function. SELECT stays
-- (under the tenant policy). Nothing in src writes staff_user; anything that needs to later goes through a definer function.
revoke insert, update, delete, truncate on staff_user from portico_app;

-- business: the request path may UPDATE exactly the columns W3's PATCH allow-list names (docs/reviews/W3-contract.md: contact_name,
-- contact_phone, website, dba, address_line1, address_line2, city, state, postal_code), and INSERT nothing. Everything else is
-- written by definer functions or not at all:
--   account_id     IS the claim. Writable, a request-path compromise that forges a staff identity could bind any business to an
--                  account of its choosing, with no token and no invitation. Only claim_business writes it.
--   contact_email  is the address a claim invitation is BOUND to: writable, an injection could redirect the next invitation (the
--                  email-change trigger would burn the open tokens, but the attacker then owns the next one). W3 does not edit it.
--   legal_name, business_type, naics, status, source, tenant_id, id, created_at: identity and classification, not self-service.
--   updated_at     is maintained by a trigger (001), which needs no column grant.
-- Column grants, so a column added later is denied until someone grants it on purpose. A new writer edits THIS list in the same commit.
do $r$
declare all_cols text;
begin
  revoke insert, update on business from portico_app;
  select string_agg(quote_ident(column_name), ', ' order by ordinal_position) into all_cols
  from information_schema.columns where table_schema = 'public' and table_name = 'business';
  execute format('revoke insert (%s), update (%s) on business from portico_app', all_cols, all_cols);   -- column grants from any earlier run
  grant update (contact_name, contact_phone, website, dba, address_line1, address_line2, city, state, postal_code) on business to portico_app;
end $r$;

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
    -- A claim link is a bearer credential: possession is control of the mailbox. It lives at most 72 h.
    ('claim_token', 'claim_token_expiry_max_72h',   $c$expires_at <= created_at + interval '72 hours'$c$),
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

-- Staff attribution of audit rows. 005's audit_append bound a business row to the session's account but left a
-- staff row's actor_id free, and 008's restrictive policy refused 'staff' rows from definers altogether. Now a
-- 'staff' row, from the application OR from a definer function, must name the staff member the verified
-- context names (so session_create can audit a sign-in as that person, and nobody can write a row as another).
alter policy audit_append on audit_event
  with check (
    tenant_id = app_tenant()
    and actor_type = app_actor_type()
    and (app_actor_type() <> 'business' or actor_id = app_account())
    and (app_actor_type() <> 'staff' or actor_id = app_staff())
  );
alter policy definer_insert_actor_type on audit_event to portico_definer
  with check (
    actor_type = 'system'
    or (actor_type = 'business' and app_actor_type() = 'business' and actor_id = app_account())
    or (actor_type = 'staff' and app_actor_type() = 'staff' and actor_id = app_staff())
  );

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
  v_old     uuid;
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
    -- A session the browser presented is replaced only if it is THIS person's: another person's token in the
    -- same tenant is not revoked by this sign-in.
    if p_replace_hash is not null then
      update app_session s set revoked_at = now()
      where s.tenant_id = p_tenant and s.token_hash = p_replace_hash and s.revoked_at is null and s.staff_id = v_staff
      returning s.id into v_old;
      if found then
        insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip, user_agent)
        values (p_tenant, 'system', 'auth.session_revoked', 'app_session', v_old,
                jsonb_build_object('actor_type', 'staff', 'staff_id', v_staff, 'reason', 'replaced_by_sign_in'), p_ip, left(p_user_agent, 512));
      end if;
    end if;
    update staff_user u set failed_logins = 0, locked_until = null, last_login_at = now()
    where u.id = v_staff and u.tenant_id = p_tenant;
    insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at, ip, user_agent)
    values (p_tenant, 'staff', v_staff, p_token_hash, v_expires, p_ip, left(p_user_agent, 512))
    returning id into v_id;
    -- The sign-in is audited HERE, in the transaction that issued the session, as the staff member it was for
    -- (the audit policies let a definer write a 'staff' row only for the staff actor the context names).
    insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after, ip, user_agent)
    values (p_tenant, 'staff', v_staff, 'auth.login_succeeded', 'staff_user', v_staff,
            jsonb_build_object('session_id', v_id), p_ip, left(p_user_agent, 512));
  elsif v_actor = 'business' and v_account is not null then
    select a.locked_until into v_locked from business_account a
    where a.id = v_account and a.tenant_id = p_tenant
      and a.status = 'active' and a.email_verified_at is not null;
    if not found or v_locked > now() then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    if p_replace_hash is not null then
      update app_session s set revoked_at = now()
      where s.tenant_id = p_tenant and s.token_hash = p_replace_hash and s.revoked_at is null and s.account_id = v_account
      returning s.id into v_old;
      if found then
        insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip, user_agent)
        values (p_tenant, 'system', 'auth.session_revoked', 'app_session', v_old,
                jsonb_build_object('actor_type', 'business', 'account_id', v_account, 'reason', 'replaced_by_sign_in'), p_ip, left(p_user_agent, 512));
      end if;
    end if;
    update business_account a set failed_logins = 0, locked_until = null, last_login_at = now()
    where a.id = v_account and a.tenant_id = p_tenant;
    insert into app_session (tenant_id, actor_type, account_id, token_hash, expires_at, ip, user_agent)
    values (p_tenant, 'business', v_account, p_token_hash, v_expires, p_ip, left(p_user_agent, 512))
    returning id into v_id;
    insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after, ip, user_agent)
    values (p_tenant, 'business', v_account, 'auth.login_succeeded', 'business_account', v_account,
            jsonb_build_object('session_id', v_id), p_ip, left(p_user_agent, 512));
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
declare
  v_id uuid; v_type text; v_staff uuid; v_acct uuid;
  v_actor text := app_actor_type(); v_ctx_staff uuid := app_staff(); v_ctx_acct uuid := app_account();
begin
  perform assert_session_tenant(p_tenant);
  -- Only the session of the actor in the verified context: another person's token in the same tenant is not
  -- revocable by presenting it, and a caller with no actor revokes nothing.
  update app_session s set revoked_at = now()
  where s.tenant_id = p_tenant and s.token_hash = p_token_hash and s.revoked_at is null
    and ((v_actor = 'staff'    and v_ctx_staff is not null and s.staff_id   = v_ctx_staff)
      or (v_actor = 'business' and v_ctx_acct  is not null and s.account_id = v_ctx_acct))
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
  v_prev     timestamptz;
begin
  perform assert_session_tenant(p_tenant);

  select a.email, a.locked_until into v_email, v_prev from business_account a
  where a.id = p_account_id and a.tenant_id = p_tenant
  for update;
  if not found then return null; end if;

  select count(*) into v_failures from login_attempt l
  where l.tenant_id = p_tenant and l.actor_type = 'business'
    and l.email = v_email and not l.succeeded
    and l.attempted_at > now() - interval '15 minutes';

  -- A failure recorded while the account is ALREADY locked (the sign-in path calls this on every rejection so the
  -- locked path costs the same as the others) changes neither the lock nor the counter: more guesses never extend it.
  update business_account a
  set failed_logins = case when a.locked_until > now() then a.failed_logins else a.failed_logins + 1 end,
      locked_until  = case when a.locked_until > now() then a.locked_until
                           when v_failures >= 10 and a.failed_logins + 1 >= 10
                           then now() + interval '15 minutes' else a.locked_until end
  where a.id = p_account_id and a.tenant_id = p_tenant
  returning a.locked_until into v_locked;

  -- The lock being NEWLY set is audited here, in the same transaction as the counter that set it
  -- (not by the caller, who could forget or fail between the two).
  if v_locked is not null and v_locked > now() and (v_prev is null or v_prev <= now()) then
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'auth.locked', 'business_account', p_account_id,
            jsonb_build_object('locked_until', v_locked, 'window_failures', v_failures + 1));
  end if;

  return v_locked;
end $fn$;

-- 007's staff twin, replaced here for the same two reasons: a failure recorded on an already-locked account must not
-- extend the lock (so the sign-in path can call it on EVERY rejection, locked included, and every rejection does the
-- same database work), and a lock newly set is audited inside the function. Ownership, search_path and grants are
-- unchanged (create or replace keeps the owner; the grant loop at the end of this file pins who may execute it).
create or replace function record_staff_login_failure(p_tenant uuid, p_staff_id uuid)
returns timestamptz
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_email    citext;
  v_failures bigint;
  v_locked   timestamptz;
  v_prev     timestamptz;
begin
  perform assert_session_tenant(p_tenant);

  select s.email, s.locked_until into v_email, v_prev from staff_user s
  where s.id = p_staff_id and s.tenant_id = p_tenant
  for update;
  if not found then return null; end if;

  select count(*) into v_failures from login_attempt l
  where l.tenant_id = p_tenant and l.actor_type = 'staff'
    and l.email = v_email and not l.succeeded
    and l.attempted_at > now() - interval '15 minutes';

  update staff_user u
  set failed_logins = case when u.locked_until > now() then u.failed_logins else u.failed_logins + 1 end,
      locked_until  = case when u.locked_until > now() then u.locked_until
                           when v_failures >= 10 and u.failed_logins + 1 >= 10
                           then now() + interval '15 minutes' else u.locked_until end
  where u.id = p_staff_id and u.tenant_id = p_tenant
  returning u.locked_until into v_locked;

  if v_locked is not null and v_locked > now() and (v_prev is null or v_prev <= now()) then
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'auth.locked', 'staff_user', p_staff_id,
            jsonb_build_object('locked_until', v_locked, 'window_failures', v_failures + 1));
  end if;

  return v_locked;
end $fn$;

-- ---------------------------------------------------------------------------
-- 6. One-time tokens
-- ---------------------------------------------------------------------------
create or replace function token_issue(
  p_tenant uuid, p_purpose text, p_token_hash text,
  p_business_id uuid default null, p_email citext default null)
returns table (token_id uuid, expires_at timestamptz, email citext, legal_name text)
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

    -- Lock order is business first, everywhere (claim_business, register_business_account, the email-change
    -- trigger), so two concurrent invitations (or an invitation and a claim) queue instead of deadlocking, and the
    -- address read here is the address the token is bound to.
    select b.id, b.contact_email, b.account_id, b.legal_name into v_biz from business b
    where b.id = p_business_id and b.tenant_id = p_tenant
    for update;
    if not found or v_biz.account_id is not null or v_biz.contact_email is null then
      raise exception 'claim_not_available' using errcode = '22023';
    end if;
    -- One outstanding invitation per business: a new one retires the old.
    update claim_token c set consumed_at = now()
    where c.tenant_id = p_tenant and c.business_id = v_biz.id and c.consumed_at is null;
    insert into claim_token (tenant_id, business_id, token_hash, recipient_email, expires_at)
    values (p_tenant, v_biz.id, p_token_hash, v_biz.contact_email, v_expires)
    returning id into v_id;
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'claim.invited', 'business', v_biz.id,
            jsonb_build_object('invited_by_staff_id', app_staff(), 'expires_at', v_expires,
                               'recipient_email_hash', encode(digest(lower(v_biz.contact_email::text), 'sha256'), 'hex')));
    -- Everything the mailer needs, from the SAME locked row the token was bound to: the address the link is sent
    -- to is the address in the token, never one the caller reads separately.
    return query select v_id, v_expires, v_biz.contact_email, v_biz.legal_name;

  elsif p_purpose = 'email_verification' then
    -- Anonymous resend. Whether anything was issued is visible only in the (empty or not) result,
    -- which the application never shows the caller.
    select a.id, a.email into v_acct from business_account a
    where a.tenant_id = p_tenant and a.email = p_email and a.email_verified_at is null and a.status = 'pending'
    for update;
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
    return query select v_id, v_expires, v_acct.email, null::text;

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
    -- Lock order: account FIRST, token second, the order token_issue's resend takes them in (the opposite order was an
    -- ABBA deadlock between a resend and a verification click). The token is read unlocked to find its account, the
    -- account is locked, then the token is locked and RE-CHECKED: if a resend retired it while the account lock was
    -- awaited, it is no longer open and the click is the ordinary invalid-token refusal.
    select t.id, t.account_id into v_tok from auth_token t
    where t.tenant_id = p_tenant and t.purpose = 'email_verification' and t.token_hash = p_token_hash
      and t.consumed_at is null and t.expires_at > now();
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    select a.id, a.email into v_acct from business_account a
    where a.id = v_tok.account_id and a.tenant_id = p_tenant for update;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    perform 1 from auth_token t
    where t.id = v_tok.id and t.tenant_id = p_tenant and t.consumed_at is null and t.expires_at > now()
    for update;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    if p_consume then
      update auth_token t set consumed_at = now() where t.id = v_tok.id;
      update business_account a
      set email_verified_at = coalesce(a.email_verified_at, now()),
          status = case when a.status = 'pending' then 'active' else a.status end
      where a.id = v_acct.id and a.tenant_id = p_tenant;
      insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
      values (p_tenant, 'system', 'auth.email_verified', 'business_account', v_acct.id,
              jsonb_build_object('token_id', v_tok.id));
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

  -- Lock order: business, then token (the email-change trigger and token_issue take them in the same order).
  -- The token is read unlocked to find its business, the business is locked, then the token is locked and
  -- re-checked: whatever changed while the business lock was awaited is seen.
  select c.id, c.business_id into v_tok from claim_token c
  where c.tenant_id = p_tenant and c.token_hash = p_token_hash
    and c.consumed_at is null and c.expires_at > now();
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  select b.contact_email into v_biz from business b
  where b.id = v_tok.business_id and b.tenant_id = p_tenant
    and b.account_id is null and b.contact_email is not null
  for update;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  select c.id, c.business_id, c.recipient_email into v_tok from claim_token c
  where c.id = v_tok.id and c.tenant_id = p_tenant and c.consumed_at is null and c.expires_at > now()
  for update;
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

  -- Lock order: business, then token (see register_business_account). The token is read unlocked to find its
  -- business, the business is locked, then the token is locked and re-checked.
  select * into v_token from claim_token c
  where c.tenant_id = p_tenant and c.token_hash = p_token_hash
    and c.consumed_at is null and c.expires_at > now();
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

  select * into v_token from claim_token c
  where c.id = v_token.id and c.tenant_id = p_tenant and c.consumed_at is null and c.expires_at > now()
  for update;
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
    -- The burn is scoped to the row's own tenant and runs as the definer under the tenant policies; with
    -- another tenant in the context it would silently burn nothing. Refuse the email change instead.
    if app_tenant() is distinct from new.tenant_id then
      raise exception 'tenant_mismatch' using errcode = '42501';
    end if;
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

-- WHO MAY EXECUTE WHAT is NOT decided here. Each function above is revoked from PUBLIC (default-deny until the
-- grants run), and db/migrations/990_role_grants.sql, the last migration, pins and applies the per-role EXECUTE lists
-- on every migrate (see docs/reviews/role-grants-contract.md): it survives a later migration that replaces a signature,
-- which a list pinned here could not. DbRoleGuard and sessions_010 [E2]/[E3] read the pin that file records.

-- The request path's audit function. record_auth_event (006) accepts the whole closed list, including the actions that
-- mean "someone signed in", "an account locked", "an address was verified", "a link was issued": only sign-in code
-- (portico_auth) may write those. portico_app records the ONE action it owns, here, and nothing else; it delegates to the
-- full function so the row, the hashed email and the tenant assertion are exactly the same.
create or replace function record_app_auth_event(
  p_tenant uuid, p_action text, p_email citext default null, p_ip inet default null, p_detail jsonb default null)
returns void
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  if p_action is null or p_action <> all (array['auth.logout']) then
    raise exception 'auth_action_not_allowed: %', coalesce(p_action, '(null)') using errcode = '42501';
  end if;
  perform record_auth_event(p_tenant, p_action, p_email, p_ip, p_detail);
end $fn$;
alter function record_app_auth_event(uuid, text, citext, inet, jsonb) owner to portico_definer;
revoke all on function record_app_auth_event(uuid, text, citext, inet, jsonb) from public;

-- The trigger function is owned by the definer too, executable by nobody directly.
alter function invalidate_claim_tokens_on_email_change() owner to portico_definer;
alter function invalidate_claim_tokens_on_email_change() set search_path = pg_catalog, public, pg_temp;
revoke all on function invalidate_claim_tokens_on_email_change() from public;

alter function begin_business_login(uuid, citext) set lock_timeout = '3s';

commit;
