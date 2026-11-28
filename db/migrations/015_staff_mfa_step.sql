-- Portico 015: a TOTP code is one-time. consume_staff_mfa_step spends a 30 s step under the staff row's lock.
--
-- WHY THIS NUMBER. 014 is W1.3's (business password reset), on the branch w1.3-reset, not yet merged here. This file takes 015
-- so the two can land in either order: they touch different functions and different 990 lines, and neither renumbers.
--
-- THE PROBLEM. TotpService accepts the current 30 s step and one either side, and kept no memory of which steps it had accepted,
-- so a code that had already signed someone in could sign in again for up to 90 s (RFC 6238 section 5.2: the verifier MUST NOT
-- accept a second attempt of the same OTP). The memory is staff_user.mfa_last_used_step, which has existed since 008.
--
-- WHY A FUNCTION. Sign-in runs on portico_auth, which holds NO table, column or sequence privilege (010): it reaches data only
-- through the definer functions it may execute. Reading and writing staff_user.mfa_last_used_step directly from the sign-in
-- request would fail with 42501 (permission denied), and widening portico_auth to do it would undo 010's rule. So the one thing
-- sign-in needs, "spend this step for this person, once", is one function owned by portico_definer, executable by portico_auth only.
--
-- WHAT THE FUNCTION DOES, in this order
--   1. assert_session_tenant(p_tenant): a tenant that is not the session's is refused (42501), as in every function here.
--   2. A null or non-positive step is a caller bug and raises 22023. It is NOT answered with "false": false means "this is a
--      replay", and a malformed step must not be audited as one.
--   3. SELECT ... FOR UPDATE on the staff row (id AND tenant): the row lock is what makes two requests that present the same code at
--      the same moment unable to both read "unused". begin_staff_login's advisory lock already serialises sign-in attempts for one
--      email; this lock is on the row itself, so the rule does not rest on that other lock staying where it is. A row that is not
--      in this tenant (another tenant's id, an unknown id) is "not found": false, and nothing is written.
--   4. A step at or below the stored one is refused (false), and nothing is written. "<=", not "<": the same step is the replay.
--   5. Otherwise the step is stored and the function returns true. Steps only ever rise.
--
-- SETTINGS, each in the function's OWN definition (CREATE OR REPLACE replaces proconfig wholesale, so an ALTER elsewhere would
-- not survive a later redefinition; 008, "RULES FOR EVERY LATER SECURITY-DEFINER FUNCTION"):
--   search_path = pg_catalog, public, pg_temp
--   lock_timeout = '3s'   a wait for the row lock longer than that raises 55P03, which the endpoint answers like any contended
--                         attempt (the same 401 as a wrong code), instead of holding a connection open.
--
-- PRIVILEGES
--   * the function is owned by portico_definer and PUBLIC may not execute it; 990 pins it for portico_auth and for nobody else;
--   * portico_definer gets UPDATE on the ONE column, mfa_last_used_step, and nothing wider (it already holds SELECT on staff_user and
--     UPDATE on failed_logins, locked_until and last_login_at from 008 and 010; the function reads under the existing definer
--     row-level policies, which are bounded to the session tenant).
--
-- ROLLBACK (db/rollback/015_down.sql; run 990_down.sql first and db/rollback/990_before_015.sql after it): drops the function and
-- revokes the column grant. It does not touch the values already stored in mfa_last_used_step (the column is 008's).
-- Tested by db/tests/rollback_015_check.sh.

begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '015 must run as a superuser (current role: %)', current_user;
  end if;
  if (select count(*) from pg_roles where rolname in ('portico_definer', 'portico_app', 'portico_auth')) <> 3 then
    raise exception '015 needs portico_definer, portico_app and portico_auth: apply 002, 008 and 010 first';
  end if;
end $r$;

create or replace function consume_staff_mfa_step(p_tenant uuid, p_staff uuid, p_step bigint)
returns boolean
language plpgsql volatile security definer
set search_path = pg_catalog, public, pg_temp
set lock_timeout = '3s'
as $fn$
declare
  v_last bigint;
begin
  perform assert_session_tenant(p_tenant);

  if p_step is null or p_step <= 0 then
    raise exception 'mfa_step_invalid' using errcode = '22023';
  end if;

  select u.mfa_last_used_step into v_last
  from staff_user u
  where u.id = p_staff and u.tenant_id = p_tenant
  for update;
  if not found then
    return false;   -- another tenant's staff id, or none: do nothing, reveal nothing
  end if;

  if v_last is not null and p_step <= v_last then
    return false;   -- spent: this step, or an earlier one, was already accepted
  end if;

  update staff_user u set mfa_last_used_step = p_step
  where u.id = p_staff and u.tenant_id = p_tenant;
  return true;
end $fn$;

alter function consume_staff_mfa_step(uuid, uuid, bigint) owner to portico_definer;
revoke all on function consume_staff_mfa_step(uuid, uuid, bigint) from public;

grant update (mfa_last_used_step) on staff_user to portico_definer;   -- consume_staff_mfa_step

commit;
