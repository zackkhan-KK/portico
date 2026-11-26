-- Portico 007: persisting a staff lockout before anyone is authenticated.
--
-- 005 added record_login_attempt (an insert plus a count) and 006 added
-- record_auth_event, but nothing could set staff_user.locked_until. A failed
-- login runs with app_actor_type() = 'none', and staff_user is staff-only under
-- RLS, so the UPDATE matches no rows. Sixth instance of the bootstrap deadlock;
-- the fix is again one narrow definer function, not a wider policy.
--
-- The function does NOT take a failure count from the caller. A caller-supplied
-- count decides the lockout, so a caller could pass 0 forever (never lock) or 10
-- on someone else's account (lock a victim out). It counts login_attempt rows
-- itself. The caller's only inputs are the tenant (asserted against the session)
-- and the staff id (checked to belong to that tenant).
--
-- Call order: record_login_attempt(..., false) first, so the failure being
-- handled is already in the window, then this function.

begin;

create or replace function record_staff_login_failure(p_tenant uuid, p_staff_id uuid)
returns timestamptz
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_email    citext;
  v_failures bigint;
  v_locked   timestamptz;
begin
  perform assert_session_tenant(p_tenant);

  select s.email into v_email
  from staff_user s
  where s.id = p_staff_id and s.tenant_id = p_tenant;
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
      -- Lock on 10 failures inside the window AND 10 consecutive failures since the
      -- account's last successful sign-in (failed_logins, which only this function
      -- raises and a verified sign-in resets). The window alone would let failures
      -- from before a successful sign-in count against the person who then signed in.
      locked_until  = case when v_failures >= 10 and u.failed_logins + 1 >= 10
                           then now() + interval '15 minutes'
                           else u.locked_until end
  where u.id = p_staff_id and u.tenant_id = p_tenant
  returning u.locked_until into v_locked;

  return v_locked;
end $fn$;

revoke all on function record_staff_login_failure(uuid, uuid) from public;
grant execute on function record_staff_login_failure(uuid, uuid) to portico_app;

commit;
