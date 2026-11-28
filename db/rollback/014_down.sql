-- Portico 014 DOWN. Executable, idempotent, run as a superuser. Run FIRST of the three (before 010_down and the rest): 990_down.sql, then this
-- file, then 990_before_014.sql (the 990 as it was before 014: it re-pins the EXECUTE lists without reset_business_password).
--
-- Removes what 014 added and restores what it changed: reset_business_password, the 'password_reset' branches of token_issue and
-- token_consume (010's two bodies are put back, verbatim), the one-hour constraint on auth_token, and the definer's two column grants on
-- business_account.
--
-- WHAT IT DOES NOT DO
--   * It does not touch data in auth_token, business_account or app_session, EXCEPT that every open password_reset token is burned first:
--     010's token_consume does not know the purpose, but a reset link must not come back to life if 014 is applied again later.
--   * It does not undo a password already reset (nor should it).
--   * It revokes the definer's UPDATE on (password_hash, password_changed_at). If a LATER migration granted the same columns for its own
--     function, roll that migration back first (newest first), or re-grant here.
--
-- Tested by db/tests/rollback_014_check.sh (snapshot before 014, apply, roll back, snapshot again: identical) and, with 990, by rollback_008/010.
begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '014 down must run as a superuser (current role: %)', current_user;
  end if;
end $r$;

-- 1. No reset link survives.
update auth_token set consumed_at = now() where purpose = 'password_reset' and consumed_at is null;

-- 2. The function 014 added.
drop function if exists reset_business_password(uuid, text, text, inet, text);
drop function if exists reset_business_password(uuid, text, text);   -- 014's first build had three arguments

-- 3. 010's token_issue and token_consume, verbatim (CREATE OR REPLACE keeps the owner, the search_path and the ACL).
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

-- 4. The one-hour ceiling, the status read's index, and the definer's two column grants (010 granted the other five).
alter table auth_token drop constraint if exists auth_token_reset_expiry_max_1h;
drop index if exists auth_token_account_purpose_created_idx;
revoke update (password_hash, password_changed_at) on business_account from portico_definer;

commit;
