-- Portico 015 DOWN. Executable, idempotent, run as a superuser. Run FIRST of three (before any older down file): 990_down.sql, then this
-- file, then 990_before_015.sql (the 990 as it was before 015: re-pins the EXECUTE lists without consume_staff_mfa_step).
--
-- Removes what 015 added: the function consume_staff_mfa_step(uuid, uuid, bigint), and portico_definer's UPDATE on
-- staff_user.mfa_last_used_step.
--
-- WHAT IT DOES NOT DO
--   * It does not touch the values already stored in staff_user.mfa_last_used_step: the column is 008's, not 015's, and the values are
--     only ever the highest TOTP step accepted for each account. (After the rollback nothing reads them, so a replay is possible again:
--     that is the point of rolling back, and the reason to roll back only to fix a deployment problem and then re-apply 015.)
--   * It revokes the definer's UPDATE on that one column. If a LATER migration granted the same column for its own function, roll that
--     migration back first (newest first), or re-grant it there.
--
-- Tested by db/tests/rollback_015_check.sh (snapshot before 015, apply, roll back, snapshot again: identical).
begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '015 down must run as a superuser (current role: %)', current_user;
  end if;
end $r$;

drop function if exists consume_staff_mfa_step(uuid, uuid, bigint);

revoke update (mfa_last_used_step) on staff_user from portico_definer;

commit;
