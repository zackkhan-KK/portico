-- Portico 006: pre-authentication audit events.
--
-- 005 made the audit log unforgeable by requiring a row's actor_type to equal
-- the session's. Correct, and it created the fifth instance of the same
-- bootstrap problem: BEFORE sign-in there is no actor. app_actor_type() is
-- 'none', which 001 does not even accept as an actor_type. So the one event
-- the City most needs recorded -- a failed login -- could not be written, and
-- the attempt raised, turning a 401 into a 500.
--
-- The fix is NOT to loosen the audit rule. It is one narrow definer function
-- that writes 'system' rows for a closed list of authentication actions, in
-- the session's own tenant, and nothing else. Any other action is refused.

begin;

create or replace function record_auth_event(
  p_tenant  uuid,
  p_action  text,
  p_email   citext default null,
  p_ip      inet   default null,
  p_detail  jsonb  default null)
returns void
language plpgsql volatile security definer set search_path = public as $fn$
begin
  perform assert_session_tenant(p_tenant);

  -- Closed list. A definer function that accepts an arbitrary action is a
  -- forge-anything primitive, which is exactly what 005 closed.
  if p_action not in (
      'auth.login_succeeded','auth.login_failed','auth.logout',
      'auth.locked','auth.unlocked',
      'auth.password_reset_requested','auth.password_reset',
      'auth.email_verification_sent','auth.email_verified',
      'auth.mfa_enrolled','auth.mfa_failed',
      'auth.session_revoked','auth.staff_invited',
      'claim.invited','claim.failed')
  then
    raise exception 'auth_action_not_allowed: %', p_action using errcode = '42501';
  end if;

  insert into audit_event (tenant_id, actor_type, actor_id, action,
                           entity_type, entity_id, after, ip)
  values (
    p_tenant, 'system', null, p_action, 'auth', null,
    -- Never store the raw address; an email in an audit row is a disclosure
    -- surface, and a failed-login log is otherwise a list of accounts worth
    -- attacking.
    jsonb_strip_nulls(
      coalesce(p_detail, '{}'::jsonb)
      || jsonb_build_object(
           'email_hash', case when p_email is null then null
                              else encode(digest(lower(p_email::text), 'sha256'), 'hex') end)),
    p_ip);
end $fn$;

revoke all on function record_auth_event(uuid, text, citext, inet, jsonb) from public;
grant execute on function record_auth_event(uuid, text, citext, inet, jsonb) to portico_app;

commit;
