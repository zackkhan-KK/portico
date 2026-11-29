-- Portico 014: a business owner who forgot the password (PILOT-READINESS gap 25), staff-assisted.
-- Design: docs/design/gap25-business-password-reset.md (approved). Rollback: db/rollback/014_down.sql.
--
-- WHAT THIS ADDS
--   token_issue(..., 'password_reset', ...)   a staff_admin (and no other role) makes a one-time link for the business's owner
--                                             account. ONE open reset token per account (a new one retires the old), 1 hour.
--                                             The link goes to the account's own sign-in address, which the token is bound to.
--                                             Audited as auth.password_reset_requested, written AS the staff member (actor_type staff,
--                                             actor_id); the row holds ids and an expiry, never the token and never an address.
--   token_consume(..., 'password_reset', ..., false)   the reset page's look-up. It never consumes: the only thing that burns a
--                                             reset token is reset_business_password, in the same transaction as the password.
--   reset_business_password(tenant, token_hash, new_hash, ip, user_agent)   portico_auth ONLY. Takes the account's SIGN-IN lock (the one
--                                             begin_business_login takes), so a sign-in and a reset of one account take turns; consumes the
--                                             token and sets the new password (password_changed_at = the moment of the change), clears the
--                                             failure count and the lock, REVOKES EVERY SESSION of the account, and writes auth.password_reset
--                                             (and auth.session_revoked when any session ended), both with the owner's ip and user agent.
--   auth_token_account_purpose_created_idx, and the one-hour CHECK added NOT VALID and then validated.
--
-- WHEN A RESET LINK STOPS WORKING (all checked when the link is used, from the CURRENT state of the account, so a change made by
-- any route, an operator's SQL included, ends it; no trigger has to see the change):
--   used (consumed_at), expired (1 hour; the table now enforces the ceiling), replaced by a newer link (the old one is consumed),
--   the account's address changed since the link was issued (the token carries the address it was issued to),
--   the password was changed since the link was issued (password_changed_at is later than the token's created_at),
--   the account is no longer active and verified (suspended, or never verified), or the account is gone.
-- An unknown, wrong-tenant or dead link is the same error.
--
-- LOCK ORDER: business, then account, then token (token_issue); sign-in advisory lock, then account, then token (reset_business_password; the
-- advisory lock is the one a sign-in takes first, then the account row in session_create); account, then token (token_consume's email_verification
-- branch). No function takes them the other way round, and token_issue takes no advisory lock.
--
-- 010 stays the source of the other two purposes: the bodies of token_issue and token_consume below are 010's, unchanged, with one
-- branch added each. db/rollback/014_down.sql puts 010's two bodies back verbatim.
--
-- ORDERING. After 010 (it replaces two of its functions) and before 990, which pins who may execute reset_business_password.

begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '014 must run as a superuser (current role: %)', current_user;
  end if;
  if to_regprocedure('token_issue(uuid,text,text,uuid,citext)') is null or to_regprocedure('token_consume(uuid,text,text,boolean)') is null then
    raise exception '014 replaces token_issue and token_consume: apply 010 first';
  end if;
end $r$;

-- A reset link lives at most an hour. (auth_token already requires expires_at > created_at.)
-- ADDED NOT VALID, THEN VALIDATED, so that the ADD itself is a catalogue change that scans nothing. BUT ADD ... NOT VALID takes ACCESS EXCLUSIVE on auth_token and holds it until the
-- transaction COMMITS, and this block is one transaction: the VALIDATE below (which would take only SHARE UPDATE EXCLUSIVE, letting writes carry on, if it ran in a transaction of its
-- own) runs while that lock is still held, so on a populated table every write to auth_token waits for the whole scan. On an empty or small table that is nothing; on a populated
-- database run the two statements BY HAND, each in its own transaction, BEFORE applying this file (it then finds the constraint valid and does nothing):
--   alter table auth_token add constraint auth_token_reset_expiry_max_1h check (purpose <> 'password_reset' or expires_at <= created_at + interval '1 hour') not valid;
--   alter table auth_token validate constraint auth_token_reset_expiry_max_1h;
-- Before validating, the rows that would fail are COUNTED and the migration refuses with that number, rather than with
-- Postgres's "check constraint is violated by some row", which names nothing. (No password_reset token existed before 014 mints them, so on a database that never ran
-- a hand-made one the count is zero; the pre-check is for the one that did.) Re-running the file validates a constraint an earlier, failed run left NOT VALID.
do $r$
declare n bigint;
begin
  if not exists (select 1 from pg_constraint where conname = 'auth_token_reset_expiry_max_1h' and conrelid = 'public.auth_token'::regclass) then
    alter table auth_token add constraint auth_token_reset_expiry_max_1h
      check (purpose <> 'password_reset' or expires_at <= created_at + interval '1 hour') not valid;
  end if;
  if exists (select 1 from pg_constraint where conname = 'auth_token_reset_expiry_max_1h' and conrelid = 'public.auth_token'::regclass and not convalidated) then
    select count(*) into n from auth_token where purpose = 'password_reset' and expires_at > created_at + interval '1 hour';
    if n > 0 then
      raise exception '014: % auth_token row(s) with purpose password_reset live longer than one hour (expires_at > created_at + 1 hour); burn or delete them, then apply 014 again', n;
    end if;
    alter table auth_token validate constraint auth_token_reset_expiry_max_1h;
  end if;
end $r$;

-- THE STATUS READ'S INDEX. GET /api/staff/businesses/{id}/password-resets answers "when was the last link made for this account?" with
--   select max(created_at) from auth_token where account_id = $1 and purpose = 'password_reset'
-- and the table's only other indexes are the unique token hash, (tenant_id, purpose) where open, and one open row per (account_id, purpose). This one makes that a single index probe
-- however many tokens an account has accumulated (nothing deletes them yet: see FOLLOW-UP below). On a database that already holds data, create it CONCURRENTLY by hand
-- BEFORE applying this file (a plain CREATE INDEX blocks writes to auth_token while it builds, and this file runs in a transaction, where CONCURRENTLY is not allowed):
--   create index concurrently if not exists auth_token_account_purpose_created_idx on auth_token (account_id, purpose, created_at desc);
-- the CREATE INDEX IF NOT EXISTS below is then a no-op.
-- FOLLOW-UP, NOT BUILT HERE: a retention sweep for consumed and expired auth_token rows (they are bearer-token HASHES and an audit trail of who was sent what, so a policy is
-- needed before anything deletes them). Recorded in artifacts/w1/w1.3/PAGES-TODO.md.
create index if not exists auth_token_account_purpose_created_idx on auth_token (account_id, purpose, created_at desc);

-- reset_business_password writes the password and its change time. Column level, on top of 010's grants.
grant update (password_hash, password_changed_at) on business_account to portico_definer;

-- ---------------------------------------------------------------------------
-- token_issue: 010's body plus the 'password_reset' branch.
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

  elsif p_purpose = 'password_reset' then
    -- STAFF ADMIN ONLY (a reviewer is not enough: a misused reset is an account takeover). The staff member comes from the
    -- verified context, never a parameter, and must be active in this tenant.
    if app_actor_type() is distinct from 'staff' or app_staff() is null then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    select u.role into v_role from staff_user u
    where u.id = app_staff() and u.tenant_id = p_tenant and u.status = 'active';
    if not found then
      raise exception 'not_authenticated' using errcode = '42501';
    end if;
    if v_role <> 'staff_admin' then
      raise exception 'insufficient_role' using errcode = '42501';
    end if;

    -- Business first, then its account. A business of another tenant, one with no account, and one whose account cannot sign in
    -- (suspended, never verified) are the same refusal: the caller learns nothing about which.
    select b.id, b.account_id, b.legal_name into v_biz from business b
    where b.id = p_business_id and b.tenant_id = p_tenant
    for update;
    if not found or v_biz.account_id is null then
      raise exception 'reset_not_available' using errcode = '22023';
    end if;
    select a.id, a.email into v_acct from business_account a
    where a.id = v_biz.account_id and a.tenant_id = p_tenant
      and a.status = 'active' and a.email_verified_at is not null
    for update;
    if not found then
      raise exception 'reset_not_available' using errcode = '22023';
    end if;

    -- One open reset link per account: a new one retires the old (the partial unique index would refuse a second open one anyway).
    v_expires := now() + interval '1 hour';
    update auth_token t set consumed_at = now()
    where t.tenant_id = p_tenant and t.account_id = v_acct.id and t.purpose = 'password_reset' and t.consumed_at is null;
    insert into auth_token (tenant_id, purpose, account_id, email, token_hash, expires_at)
    values (p_tenant, 'password_reset', v_acct.id, v_acct.email, p_token_hash, v_expires)
    returning id into v_id;
    -- Written AS the staff member (actor_type 'staff', actor_id = the verified context's staff id: the audit policies let a definer write a staff row only for
    -- exactly that actor), so the audit trail's actor column says who made the link, not only the `after` payload. Ids and an expiry. No token, no address.
    insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
    values (p_tenant, 'staff', app_staff(), 'auth.password_reset_requested', 'business_account', v_acct.id,
            jsonb_build_object('via', 'staff', 'staff_id', app_staff(), 'business_id', v_biz.id, 'expires_at', v_expires));
    -- The address returned is the one the token was bound to, from the same locked row.
    return query select v_id, v_expires, v_acct.email, v_biz.legal_name;

  else
    raise exception 'token_purpose_invalid' using errcode = '22023';
  end if;
end $fn$;

-- ---------------------------------------------------------------------------
-- token_consume: 010's body plus the 'password_reset' LOOK-UP (never a consume).
-- ---------------------------------------------------------------------------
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

  elsif p_purpose = 'password_reset' then
    -- The reset page's question "is this link still good?". It consumes nothing: a reset token is burned only by
    -- reset_business_password, in the transaction that sets the password. (Same conditions as there; keep the two in step.)
    if p_consume then raise exception 'token_purpose_invalid' using errcode = '22023'; end if;
    select t.id, t.account_id, t.email, t.created_at into v_tok from auth_token t
    where t.tenant_id = p_tenant and t.purpose = 'password_reset' and t.token_hash = p_token_hash
      and t.consumed_at is null and t.expires_at > now();
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    select a.id, a.email into v_acct from business_account a
    where a.id = v_tok.account_id and a.tenant_id = p_tenant
      and a.status = 'active' and a.email_verified_at is not null
      and a.email = v_tok.email
      and coalesce(a.password_changed_at, '-infinity'::timestamptz) <= v_tok.created_at;
    if not found then raise exception 'token_invalid' using errcode = '22023'; end if;
    return query select null::uuid, null::text, v_acct.email, true;

  else
    raise exception 'token_purpose_invalid' using errcode = '22023';
  end if;
end $fn$;

-- ---------------------------------------------------------------------------
-- reset_business_password: the one place a reset token is burned and a password replaced.
-- ---------------------------------------------------------------------------
-- 014's first build of this function took three arguments. Nothing shipped it, but a database that applied that build must not end up with two overloads
-- (990 refuses a security-definer function nobody decided about): drop it, if it is there.
drop function if exists reset_business_password(uuid, text, text);

-- p_ip and p_user_agent are the owner's own request (the application passes the TCP peer, as session_create gets it, and the header, which is cut to 512
-- characters here), recorded on BOTH audit rows this function writes, so "who reset this account, from where" is answerable. They are forensics, not a credential.
create or replace function reset_business_password(p_tenant uuid, p_token_hash text, p_password_hash text, p_ip inet, p_user_agent text)
returns uuid
-- lock_timeout, as begin_business_login (010) and begin_staff_login (008) have it: the advisory lock and the row locks below are waited for at most three seconds, then 55P03.
-- Without it a sign-in that holds the account's lock and never lets go holds every reset for that account behind it for ever. Inline, not an ALTER FUNCTION: a later
-- CREATE OR REPLACE that forgot the setting would drop it silently.
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp set lock_timeout = '3s' as $fn$
declare v_tok record; v_acct record; v_ended bigint; v_ua text := left(p_user_agent, 512);
begin
  perform assert_session_tenant(p_tenant);
  -- The hash is made by the application (Argon2id, as at claim); anything else, an empty string included, is refused.
  if p_password_hash is null or p_password_hash not like '$argon2id$%' then
    raise exception 'password_hash_invalid' using errcode = '22023';
  end if;
  if p_token_hash is null or p_token_hash !~ '^[0-9a-f]{64}$' then
    raise exception 'token_invalid' using errcode = '22023';
  end if;

  -- The token is read UNLOCKED, only to learn whose it is and which address it was issued to.
  select t.id, t.account_id, t.email into v_tok from auth_token t
  where t.tenant_id = p_tenant and t.purpose = 'password_reset' and t.token_hash = p_token_hash
    and t.consumed_at is null and t.expires_at > now();
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  -- THE SIGN-IN LOCK. begin_business_login (010) takes this very lock, keyed the same way, for the whole of a sign-in's decision and its session insert. Taking it here
  -- (BEFORE the account row lock, the order a sign-in takes them in: advisory lock, then the account row in session_create, so the two cannot deadlock) makes a sign-in
  -- and a reset of one account take turns. Without it a sign-in that had already read the OLD hash could insert its session AFTER this function revoked the account's
  -- sessions and with an issued_at later than password_changed_at, and the new password would not have ended it. Now a sign-in that began first has committed its session
  -- before the revoke below runs (so the revoke ends it); one that begins after waits for this transaction and then reads the NEW hash (a stale sign-in, refused).
  perform pg_advisory_xact_lock(hashtextextended('business:' || p_tenant::text || ':' || lower(v_tok.email::text), 0));

  -- Lock order from here: account, then token (as token_consume's email_verification branch). The account is locked and checked AS IT IS NOW, after the wait for the
  -- sign-in lock: still active and verified, and still signing in with the address the lock was taken for (if the address changed while we waited, we hold the wrong
  -- key and the link is dead anyway).
  select a.id, a.email, a.password_changed_at into v_acct from business_account a
  where a.id = v_tok.account_id and a.tenant_id = p_tenant
    and a.status = 'active' and a.email_verified_at is not null
    and a.email = v_tok.email
  for update;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  -- Then the token is locked and RE-CHECKED: whatever happened while the two locks were awaited (a second use of the same link, a newer link, a password change,
  -- the link expiring) is seen here.
  select t.id into v_tok from auth_token t
  where t.id = v_tok.id and t.tenant_id = p_tenant and t.consumed_at is null and t.expires_at > now()
    and coalesce(v_acct.password_changed_at, '-infinity'::timestamptz) <= t.created_at      -- no password change since it was issued
  for update;
  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;

  update auth_token t set consumed_at = now() where t.id = v_tok.id;
  -- clock_timestamp(), not now(): now() is the START of this transaction, and a session whose own transaction started after that (a sign-in that waited on the
  -- lock above) would carry an issued_at later than a password_changed_at that was taken before it. clock_timestamp() is the moment of the change.
  update business_account a
  set password_hash = p_password_hash, password_changed_at = clock_timestamp(), failed_logins = 0, locked_until = null
  where a.id = v_acct.id and a.tenant_id = p_tenant;

  -- EVERY session of the account ends, the one in this browser included (session_validate would refuse the older ones anyway,
  -- because they predate password_changed_at; this makes it a fact in the table, not an inference).
  update app_session s set revoked_at = now()
  where s.tenant_id = p_tenant and s.account_id = v_acct.id and s.revoked_at is null;
  get diagnostics v_ended = row_count;
  if v_ended > 0 then
    insert into audit_event (tenant_id, actor_type, action, entity_type, after, ip, user_agent)
    values (p_tenant, 'system', 'auth.session_revoked', 'app_session',
            jsonb_build_object('scope', 'all', 'count', v_ended, 'actor_type', 'business', 'account_id', v_acct.id, 'reason', 'password_reset'), p_ip, v_ua);
  end if;

  -- The token id and the account id: enough to tie this row to the request that made the link. Not the token, not an address.
  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip, user_agent)
  values (p_tenant, 'system', 'auth.password_reset', 'business_account', v_acct.id,
          jsonb_build_object('via', 'reset_link', 'token_id', v_tok.id, 'sessions_revoked', v_ended), p_ip, v_ua);
  return v_acct.id;
end $fn$;

-- Ownership and search_path as 010 sets them for its functions. WHO MAY EXECUTE WHAT is 990's decision, not this file's.
do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'token_issue(uuid, text, text, uuid, citext)'::regprocedure,
    'token_consume(uuid, text, text, boolean)'::regprocedure,
    'reset_business_password(uuid, text, text, inet, text)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('alter function %s set search_path = pg_catalog, public, pg_temp', f);
    execute format('revoke all on function %s from public', f);
  end loop;
end $r$;

commit;
