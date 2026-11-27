-- Portico 990 DOWN. Executable, idempotent, run as a superuser. Run FIRST (before 010_down and 011_down).
--
-- Drops the pin table. It does NOT touch any EXECUTE grant: those belong to the functions, and the down file of the
-- migration that changed them (010_down for the sign-in functions) puts its own previous grants back. To get the
-- previous per-role lists, roll that migration back, restore the previous version of 990_role_grants.sql, and apply it.
-- Tested by db/tests/rollback_010_check.sh.
begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '990 down must run as a superuser (current role: %)', current_user;
  end if;
end $r$;

drop table if exists role_execute_pin;

commit;
