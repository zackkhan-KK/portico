-- Portico 012: full export (flow 5), REQUEST SIDE. Contract: docs/reviews/W5-prerequisites.md items 1-5 and docs/reviews/W5.1-round1.md.
-- The worker half (claim, page, complete, fail) follows once 011 has created portico_scanner; nothing here depends on it.
--
-- WHAT THIS CLOSES
--   1. export_job.requested_by was a plain foreign key the caller wrote: staff of tenant A could name a staff user of
--      tenant B. Now the caller writes nothing: export_request() takes requested_by from the verified session.
--   2. Staff could UPDATE any column of their jobs (status, storage_key, row_count) and DELETE them, unaudited. portico_app
--      now has no INSERT, UPDATE or DELETE on export_job at all; the only writers are definer functions, each audited.
--   3. Every request, every REPEATED request and every download writes an audit row: who (staff id), what (scope, format, row
--      count). The storage key is never in an audit row.
--   4. storage_key is not readable on the request path: portico_app has column-level SELECT on every column EXCEPT
--      storage_key, attempts and lease_until. The only way the API process learns a storage key is export_download_open,
--      which checks the caller, the tenant, the status, the key's prefix and the window, and audits the download.
--   5. The role gate is the database's, as token_issue's is: staff_admin only, for the request AND the download.
--   6. LEGACY ROWS (before this migration staff could write the table freely, so a row can say anything). The first time 012 runs
--      it marks every pre-existing row that has a storage key, or is queued, running or complete, as failed with failure_code
--      'legacy' and no key, and writes ONE audit row per affected tenant (export.legacy_cleanup, with the count). Nothing is
--      deleted. It runs once: it is skipped when failure_code already exists, so a re-apply never touches a job made since.
--   7. ONE OPEN FULL EXPORT PER TENANT IS ENFORCED BY THE SCHEMA (partial unique index export_job_one_open_full_csv), not by a
--      lock: the index is the arbiter, there is no advisory lock to hold or to starve. Two concurrent requests give one row and
--      the same job id (db/tests/export_two_session_check.sh).
--   8. A STUCK JOB NEVER BLOCKS A TENANT. A job queued for more than 15 minutes, or running with a lease that has expired, is
--      abandoned: export_request marks it failed / 'abandoned' before it makes a new one. The 15 minutes is one constant, in
--      export_request. A fresh job, or a running one with a live lease, still dedupes.
--   9. The table says what the function says (a second writer, the owner, is held to the same shape): scope 'full' and format
--      'csv'; a 'complete' job has a storage key and a completion time. Both are NOT VALID checks (enforced on every new or changed
--      row) validated in a SEPARATE transaction at the end, so a deployment with an old row that cannot satisfy one still migrates:
--      the status check is validated always (the cleanup above guarantees it), the scope/format one only if no row violates it.
--
-- WHAT THE ROLE GATE DOES NOT DO. It stops an honest caller with the wrong role, and a caller of another tenant. It does NOT stop a
-- request path that FORGES the identity settings (app.actor_type, app.staff_id, app.tenant_id) on a portico_app connection: that
-- is PILOT-READINESS gap 17, which the export case is recorded under. Nothing here claims more.
--
-- ROLE MATRIX: UNVERIFIED against the product proposal (escalation 3; the proposal's role matrix is not in the repository
-- yet). staff_admin only to request and to download; any staff role reads job status (the existing tenant RLS, now through
-- the column list above). If the proposal differs, this file and its tests change together.
--
-- FUNCTIONS (security definer, owner portico_definer, search_path pinned, EXECUTE revoked from PUBLIC here and granted by 990)
--   export_request(p_tenant uuid, p_scope text, p_format text)
--       returns (job_id uuid, status text, created_at timestamptz, already_open boolean)      portico_app
--     42501 not_authenticated   not a staff session, or the staff user is not an ACTIVE member of p_tenant
--     42501 insufficient_role   an active staff member below staff_admin
--     42501 tenant_mismatch     p_tenant is not the session's tenant (assert_session_tenant)
--     22023 export_unsupported  anything but scope 'full' and format 'csv'
--     Idempotent: while the tenant has an open (queued, or running with a live lease) full/csv export, asking again returns THAT job
--     (already_open = true), makes no second row, and audits export.request_reused (who asked, and whose job it is).
--   export_download_open(p_tenant uuid, p_job uuid) returns (storage_key text, row_count bigint)       portico_app
--     the same three 42501 gates, then
--     22023 export_not_available   unknown job, another tenant's job, a job that is not complete, a key that is not under
--                                  exports/<this tenant>/, or a completed_at in the future: ONE answer for all of them
--     22023 export_expired         complete, but completed more than one hour ago (the download window)
--     Audits export.downloaded (who, scope, row count). The API streams the file from the returned key and never returns it.
--   The definer holds COLUMN-level rights only (insert tenant_id, requested_by, scope, format; update status, failure_code; select the
--   columns the two functions read): no table-level grant.
--
-- EXPORT COLUMNS (fixed here so the worker slice cannot widen them silently; flagged: the proposal has not been checked; enforcement
-- is the worker half's column-level SELECT with an allow-list test)
--   The export is personal data about the tenant's businesses and the people who wrote to them, so it carries what a
--   tenant needs to hold its own records and leaves out what is internal.
--   businesses.csv   id, legal_name, dba, business_type, naics, contact_name, contact_email, contact_phone, address_line1,
--                    address_line2, city, state, postal_code, website, status, source, claimed (true/false), created_at, updated_at
--   submissions.csv  id, business_id, form key and version, status, submitter_email, submitted_at, reviewed_at, answers (JSON)
--   LEFT OUT on purpose: business.account_id (an internal link; "claimed" says what matters), submission_note (internal staff
--   notes), assigned_to and reviewed_by (staff ids), idempotency_key, claim and session tokens and password hashes, audit
--   rows, uploaded documents and their storage keys, and every IP address.
--
-- NOT IN THIS ROUND: 002's loop re-grants portico_app table-level rights on every staff table each time 002 is re-applied; for export_job
-- that re-grant is undone by this file when it re-runs (it is the last to touch the table) and is caught by the startup guard
-- (DbRoleGuard refuses a request role that can write export_job or read storage_key), the same pattern as staff_user.
--
-- ROLLBACK: db/rollback/012_down.sql (restores the 002 table privileges byte for byte; drops the functions, the index, the checks, the
-- columns and its two pin rows). db/rollback/990_before_012.sql is 990 as it was before this migration, to re-apply after the down.
-- 990 is edited in the same commit: two portico_app pins.

begin;

-- ---------------------------------------------------------------------------
-- 0. Is this the FIRST application? (decided before the columns exist, used for the one-time cleanup in 2)
-- ---------------------------------------------------------------------------
create temporary table if not exists _export_012_first_run (first boolean) on commit drop;
truncate _export_012_first_run;
insert into _export_012_first_run
select not exists (select 1 from information_schema.columns
                   where table_schema = 'public' and table_name = 'export_job' and column_name = 'failure_code');

-- ---------------------------------------------------------------------------
-- 1. Columns the worker half will use; the request path may read only failure_code.
-- ---------------------------------------------------------------------------
alter table export_job add column if not exists attempts     int not null default 0;
alter table export_job add column if not exists lease_until  timestamptz;
alter table export_job add column if not exists failure_code text;
alter table export_job drop constraint if exists export_job_failure_code_check;
alter table export_job add constraint export_job_failure_code_check
  check (failure_code is null or failure_code in ('storage_error', 'source_error', 'attempts_exhausted', 'internal', 'legacy', 'abandoned'));

-- ---------------------------------------------------------------------------
-- 2. Legacy rows, ONCE: nothing written before this migration is trusted to be what it says.
-- ---------------------------------------------------------------------------
do $r$
declare v_first boolean;
begin
  select first into v_first from _export_012_first_run;
  if not coalesce(v_first, false) then return; end if;

  with fixed as (
    update export_job
       set status = 'failed', storage_key = null, failure_code = 'legacy'
     where storage_key is not null or status in ('queued', 'running', 'complete')
    returning tenant_id)
  insert into audit_event (tenant_id, actor_type, action, entity_type, after)
  select tenant_id, 'system', 'export.legacy_cleanup', 'export_job', jsonb_build_object('rows', count(*))
  from fixed group by tenant_id;
end $r$;

-- ---------------------------------------------------------------------------
-- 3. The table says what the function says. NOT VALID: enforced on every new or changed row now; validated at the end.
-- ---------------------------------------------------------------------------
do $r$
begin
  if not exists (select 1 from pg_constraint where conrelid = 'export_job'::regclass and conname = 'export_job_scope_format_check') then
    alter table export_job add constraint export_job_scope_format_check check (scope = 'full' and format = 'csv') not valid;
  end if;
  if not exists (select 1 from pg_constraint where conrelid = 'export_job'::regclass and conname = 'export_job_complete_has_key_check') then
    alter table export_job add constraint export_job_complete_has_key_check
      check (status <> 'complete' or (storage_key is not null and completed_at is not null)) not valid;
  end if;
end $r$;

-- ONE open full export per tenant, by the schema. (After the cleanup: no pre-existing row is open.)
create unique index if not exists export_job_one_open_full_csv on export_job (tenant_id)
  where scope = 'full' and format = 'csv' and status in ('queued', 'running');
create index if not exists export_job_tenant_created_idx on export_job (tenant_id, created_at desc);

-- ---------------------------------------------------------------------------
-- 4. Privileges. 002 granted portico_app select/insert/update/delete on every staff table; this table is now written only
--    through definer functions and read only through a column list that leaves the storage key out. The definer holds COLUMN rights.
-- ---------------------------------------------------------------------------
revoke all on export_job from portico_app;
grant select (id, tenant_id, requested_by, scope, format, filter, status, row_count, created_at, completed_at, failure_code)
  on export_job to portico_app;

revoke all on export_job from portico_definer;
grant insert (tenant_id, requested_by, scope, format) on export_job to portico_definer;
grant select (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, created_at, completed_at, lease_until)
  on export_job to portico_definer;
grant update (status, failure_code) on export_job to portico_definer;      -- the abandoned-job rule

-- ---------------------------------------------------------------------------
-- 5. export_request
-- ---------------------------------------------------------------------------
create or replace function export_request(p_tenant uuid, p_scope text, p_format text)
returns table (job_id uuid, status text, created_at timestamptz, already_open boolean)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_abandon_after constant interval := interval '15 minutes';   -- the ONE place the grace is named
  v_role    text;
  v_id      uuid;
  v_status  text;
  v_created timestamptz;
  v_owner   uuid;
begin
  perform assert_session_tenant(p_tenant);

  -- The requester is whoever the VERIFIED session says, never a parameter: a real, ACTIVE member of this tenant.
  if app_actor_type() is distinct from 'staff' or app_staff() is null then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  select u.role into v_role from staff_user u
  where u.id = app_staff() and u.tenant_id = p_tenant and u.status = 'active';
  if not found then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  if v_role <> 'staff_admin' then
    raise exception 'insufficient_role' using errcode = '42501';
  end if;

  if p_scope is distinct from 'full' or p_format is distinct from 'csv' then
    raise exception 'export_unsupported' using errcode = '22023';
  end if;

  -- A stuck job never blocks the tenant: queued for too long, or running with a lease that has run out, is abandoned.
  update export_job j set status = 'failed', failure_code = 'abandoned'
  where j.tenant_id = p_tenant and j.scope = 'full' and j.format = 'csv'
    and ((j.status = 'queued'  and j.created_at < now() - c_abandon_after)
      or (j.status = 'running' and coalesce(j.lease_until, j.created_at + c_abandon_after) < now()));

  -- One open export per tenant: the partial unique index is the arbiter. Two admins clicking at once get the same job.
  v_id := null;
  insert into export_job (tenant_id, requested_by, scope, format)
  values (p_tenant, app_staff(), 'full', 'csv')
  on conflict do nothing
  returning id, status, created_at into v_id, v_status, v_created;

  if v_id is null then
    select j.id, j.status, j.created_at, j.requested_by into v_id, v_status, v_created, v_owner
    from export_job j
    where j.tenant_id = p_tenant and j.scope = 'full' and j.format = 'csv' and j.status in ('queued', 'running')
    order by j.created_at
    limit 1;
    insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
    values (p_tenant, 'staff', app_staff(), 'export.request_reused', 'export_job', v_id,
            jsonb_build_object('scope', 'full', 'format', 'csv', 'job_requested_by', v_owner));
    return query select v_id, v_status, v_created, true;
    return;
  end if;

  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'staff', app_staff(), 'export.requested', 'export_job', v_id,
          jsonb_build_object('scope', 'full', 'format', 'csv'));

  return query select v_id, v_status, v_created, false;
end $fn$;

-- ---------------------------------------------------------------------------
-- 6. export_download_open
-- ---------------------------------------------------------------------------
create or replace function export_download_open(p_tenant uuid, p_job uuid)
returns table (storage_key text, row_count bigint)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_role  text;
  v_job   record;
begin
  perform assert_session_tenant(p_tenant);

  if app_actor_type() is distinct from 'staff' or app_staff() is null then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  select u.role into v_role from staff_user u
  where u.id = app_staff() and u.tenant_id = p_tenant and u.status = 'active';
  if not found then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  if v_role <> 'staff_admin' then
    raise exception 'insufficient_role' using errcode = '42501';
  end if;

  -- Unknown, another tenant's, not-yet-complete, a key outside this tenant's prefix and a completion time in the future are ONE
  -- answer: the caller learns nothing about jobs it cannot download, and a planted row cannot be downloaded for ever.
  select j.id, j.scope, j.format, j.storage_key, j.row_count, j.completed_at into v_job
  from export_job j
  where j.id = p_job and j.tenant_id = p_tenant and j.status = 'complete' and j.storage_key is not null
    and j.storage_key like 'exports/' || p_tenant::text || '/%'
    and j.completed_at <= now();
  if not found then
    raise exception 'export_not_available' using errcode = '22023';
  end if;
  if v_job.completed_at < now() - interval '1 hour' then
    raise exception 'export_expired' using errcode = '22023';
  end if;

  -- The storage key is deliberately NOT in this row.
  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'staff', app_staff(), 'export.downloaded', 'export_job', v_job.id,
          jsonb_build_object('scope', v_job.scope, 'format', v_job.format, 'row_count', v_job.row_count));

  return query select v_job.storage_key, v_job.row_count;
end $fn$;

do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'export_request(uuid, text, text)'::regprocedure,
    'export_download_open(uuid, uuid)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('alter function %s set search_path = pg_catalog, public, pg_temp', f);
    execute format('revoke all on function %s from public', f);
  end loop;
end $r$;
-- WHO MAY EXECUTE: decided in 990_role_grants.sql (portico_app, both), like every definer function.

commit;

-- ---------------------------------------------------------------------------
-- 7. Validate the checks, in a SEPARATE transaction (a long validation must not hold the migration's locks).
-- ---------------------------------------------------------------------------
begin;
alter table export_job validate constraint export_job_complete_has_key_check;
do $r$
begin
  -- A deployment whose old rows (scope or format other than full/csv) cannot satisfy it keeps the check NOT VALID: still enforced for every
  -- new or changed row, which is what matters.
  if not exists (select 1 from export_job where not (scope = 'full' and format = 'csv')) then
    alter table export_job validate constraint export_job_scope_format_check;
  end if;
end $r$;
commit;
