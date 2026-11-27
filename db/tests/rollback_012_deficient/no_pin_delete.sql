-- A DEFICIENT 012_down: it does everything except remove its two role_execute_pin rows. rollback_012_check.sh must go red against it,
-- on the snapshot comparison (the pin rows), and not by accident.
begin;
drop function if exists export_request(uuid, text, text);
drop function if exists export_download_open(uuid, uuid);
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
  end if;
end $r$;
commit;
