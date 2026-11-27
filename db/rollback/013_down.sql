-- Rollback of db/migrations/013_export_worker.sql (the export WORKER side). Idempotent. Newest first: 013_down, 012_down, 990_down, 011_down, 010_down. Run it BEFORE
-- 012_down.sql, then re-apply 990 from db/rollback/990_before_013.sql (990 as it was before 013: the current 990 pins the ten worker and retention functions and would refuse
-- to run without them).
--
-- Removes everything 013 added: the eleven functions (seven of the worker, four of the retention sweep), their eleven role_execute_pin rows, the purged_at column and the partial index on it, the definer's two
-- policies on export_job and the column rights it granted (UPDATE storage_key, row_count, completed_at, lease_until, attempts), putting the definer back to exactly what 012 granted
-- (012 itself grants the SELECT on attempts and failure_code). Jobs the
-- worker already ran keep their rows (status, storage_key, row_count): they are data, not schema. Files the worker wrote are not in the database: DELETE THE
-- OBJECTS under the export store's exports/ prefix first if the rows are to be removed with 012_down.
begin;

drop function if exists export_tenants_with_work();
drop function if exists export_claim(uuid, integer);
drop function if exists export_renew_lease(uuid, uuid, integer, integer);
drop function if exists export_businesses_page(uuid, uuid, integer, uuid, integer);
drop function if exists export_submissions_page(uuid, uuid, integer, uuid, integer);
drop function if exists export_complete(uuid, uuid, integer, text, bigint);
drop function if exists export_fail(uuid, uuid, integer, text);
drop function if exists export_purge_candidates(uuid, integer);          -- the round 1 signature, in case a database ran that 013
drop function if exists export_purge_candidates(uuid, integer, uuid);
drop function if exists export_purge_mark(uuid, uuid, boolean);
drop function if exists export_part_purgeable(uuid, text[]);
drop function if exists export_purge_tenants();

-- The page cursor's indexes and the key check.
drop index if exists business_tenant_id_idx;
drop index if exists submission_tenant_id_idx;
drop index if exists export_job_unpurged_idx;

-- The pin: 990 recorded these signatures; leaving them would make the next guard check ask for functions that no longer exist.
do $r$
begin
  if to_regclass('public.role_execute_pin') is not null then
    delete from role_execute_pin where signature in (
      'export_tenants_with_work()', 'export_claim(uuid,integer)', 'export_renew_lease(uuid,uuid,integer,integer)',
      'export_businesses_page(uuid,uuid,integer,uuid,integer)', 'export_submissions_page(uuid,uuid,integer,uuid,integer)',
      'export_complete(uuid,uuid,integer,text,bigint)', 'export_fail(uuid,uuid,integer,text)',
      'export_purge_candidates(uuid,integer)', 'export_purge_candidates(uuid,integer,uuid)', 'export_purge_mark(uuid,uuid,boolean)', 'export_part_purgeable(uuid,text[])',
      'export_purge_tenants()');
  end if;
end $r$;

do $r$
begin
  if to_regclass('public.export_job') is not null then
    alter table export_job drop constraint if exists export_job_storage_key_check;
    drop policy if exists definer_select on export_job;
    drop policy if exists definer_update on export_job;
    revoke update (storage_key, row_count, completed_at, lease_until, attempts) on export_job from portico_definer;
    alter table export_job drop column if exists purged_at;   -- the sweep's bookkeeping goes with the functions; the files it deleted are gone either way
  end if;
end $r$;

commit;
