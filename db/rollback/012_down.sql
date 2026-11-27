-- Rollback of db/migrations/012_export.sql (request side). Idempotent. Run it BEFORE 990_down.sql and 010_down.sql (newest first), then
-- re-apply 990 from db/rollback/990_before_012.sql (990 as it was before 012: the current 990 pins the two export functions and would
-- refuse to run without them).
--
-- Restores exactly what 002 granted (portico_app: select, insert, update, delete on export_job, table level) and removes everything
-- 012 added: the two functions, their two role_execute_pin rows, the definer's column rights, the unique index, the two checks, the
-- failure_code check, and the columns attempts, lease_until and failure_code. THE COLUMNS GO WITH THEIR DATA: a failure_code, attempt
-- count or lease recorded since 012 is lost, and rows 012 marked 'legacy' stay failed with no key (they were not trustworthy before).
-- Export files already written are not touched (they are not in the database): DELETE THEM FIRST (the objects under the export store's
-- exports/ prefix), because this file removes the rows that name them and nothing else would.
begin;

drop function if exists export_request(uuid, text, text, integer);
drop function if exists export_download_open(uuid, uuid, integer);
drop function if exists export_request(uuid, text, text);
drop function if exists export_download_open(uuid, uuid);

-- The pin: 990 recorded these two signatures; leaving them would make the next guard check ask for functions that no longer exist.
do $r$
begin
  if to_regclass('public.role_execute_pin') is not null then
    delete from role_execute_pin where signature in ('export_request(uuid,text,text,integer)', 'export_download_open(uuid,uuid,integer)', 'export_request(uuid,text,text)', 'export_download_open(uuid,uuid)');
  end if;
end $r$;

do $r$
begin
  if to_regclass('public.export_job') is not null then
    drop index if exists export_job_one_open_full_csv;
    drop index if exists export_job_tenant_created_idx;
    revoke all on export_job from portico_definer;
    revoke all on export_job from portico_app;
    grant select, insert, update, delete on export_job to portico_app;
    alter table export_job drop constraint if exists export_job_scope_format_check;
    alter table export_job drop constraint if exists export_job_complete_has_key_check;
    alter table export_job drop constraint if exists export_job_failure_code_check;
    alter table export_job drop column if exists failure_code;
    alter table export_job drop column if exists lease_until;
    alter table export_job drop column if exists attempts;
    alter table export_job drop column if exists opens;
  end if;
end $r$;

drop table if exists export_migration_marker;

commit;
