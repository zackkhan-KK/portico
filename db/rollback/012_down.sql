-- Rollback of db/migrations/012_export.sql (request side). Idempotent. Run it BEFORE 990_down.sql and 010_down.sql (newest first);
-- re-run 990 from the version of the file that does not pin the two export functions.
--
-- Restores exactly what 002 granted (portico_app: select, insert, update, delete on export_job, table level) and removes everything
-- 012 added: the two functions, the definer's grants, the failure_code check, and the columns attempts, lease_until and
-- failure_code. THE COLUMNS GO WITH THEIR DATA: a failure_code, attempt count or lease recorded since 012 is lost. Export files
-- already written are not touched (they are not in the database).
begin;

drop function if exists export_request(uuid, text, text);
drop function if exists export_download_open(uuid, uuid);

do $r$
begin
  if to_regclass('public.export_job') is not null then
    revoke all on export_job from portico_definer;
    revoke all on export_job from portico_app;
    grant select, insert, update, delete on export_job to portico_app;
    alter table export_job drop constraint if exists export_job_failure_code_check;
    alter table export_job drop column if exists failure_code;
    alter table export_job drop column if exists lease_until;
    alter table export_job drop column if exists attempts;
  end if;
end $r$;

commit;
