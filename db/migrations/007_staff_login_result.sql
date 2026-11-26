-- Portico 007: persisting a staff lockout before anyone is authenticated.
--
-- 005 added record_login_attempt (an insert plus a count) and 006 added
-- record_auth_event, but nothing could set staff_user.locked_until. A failed
-- login runs with app_actor_type() = 'none', and staff_user is staff-only under
-- RLS, so the UPDATE matches no rows. Sixth instance of the bootstrap deadlock;
-- the fix is again narrow definer functions, not a wider policy.
--
-- Two functions:
--
--   begin_staff_login(p_tenant, p_email)
--     Takes a transaction-scoped advisory lock keyed on (tenant, lowercased email).
--     The application calls it FIRST in /login and /mfa/verify, so concurrent
--     attempts on one account run one at a time: each reads the lock state the
--     previous attempt committed. Without it every request in a burst reads
--     locked_until = null and counts only committed rows, so a burst of N parallel
--     guesses gets N tries and may never lock the account. The lock is released
--     when the request transaction commits or rolls back.
--
--   record_staff_login_failure(p_tenant, p_staff_id)
--     Does NOT take a failure count from the caller. A caller-supplied count decides
--     the lockout, so a caller could pass 0 forever (never lock) or 10 on someone
--     else's account (lock a victim out). It locks the staff row, then counts
--     login_attempt rows itself. A lock needs BOTH 10 failures inside the 15-minute
--     window AND 10 consecutive failures since the last successful sign-in
--     (failed_logins, raised only here and reset by a verified sign-in), so failures
--     from before a successful sign-in never count against the person who then
--     signed in.
--
-- Call order for a failed attempt: record_login_attempt(..., false) first, so the
-- failure being handled is already in the window, then record_staff_login_failure.
--
-- KNOWN LIMIT: these are security definer functions owned by the migration role.
-- They work because that owner bypasses FORCE ROW LEVEL SECURITY, not because they
-- run under a role with an explicit policy. A dedicated NOBYPASSRLS portico_definer
-- role with its own policies arrives in 008; until then do not run migrations as a
-- role that is subject to RLS.
--
-- ROLLBACK (no data is changed by this file; the columns it writes already exist):
--   drop function if exists record_staff_login_failure(uuid, uuid);
--   drop function if exists begin_staff_login(uuid, citext);

begin;

create or replace function begin_staff_login(p_tenant uuid, p_email citext)
returns void
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  perform pg_advisory_xact_lock(hashtextextended(p_tenant::text || ':' || lower(p_email::text), 0));
end $fn$;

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

revoke all on function begin_staff_login(uuid, citext) from public;
grant execute on function begin_staff_login(uuid, citext) to portico_app;
revoke all on function record_staff_login_failure(uuid, uuid) from public;
grant execute on function record_staff_login_failure(uuid, uuid) to portico_app;

commit;
