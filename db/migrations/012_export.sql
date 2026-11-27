-- Portico 012: full export (flow 5), REQUEST SIDE. Contract: docs/reviews/W5-prerequisites.md items 1-5, approved design 27 Nov.
-- The worker half (claim, page, complete, fail) follows once 011 has created portico_scanner; nothing here depends on it.
--
-- WHAT THIS CLOSES
--   1. export_job.requested_by was a plain foreign key the caller wrote: staff of tenant A could name a staff user of
--      tenant B. Now the caller writes nothing: export_request() takes requested_by from the verified session.
--   2. Staff could UPDATE any column of their jobs (status, storage_key, row_count) and DELETE them, unaudited. portico_app
--      now has no INSERT, UPDATE or DELETE on export_job at all; the only writers are definer functions, each audited.
--   3. Every request and every download writes an audit row: who (staff id), what (scope, format, row count). The storage
--      key is never in an audit row.
--   4. storage_key is not readable on the request path: portico_app has column-level SELECT on every column EXCEPT
--      storage_key, attempts and lease_until. The only way the API process learns a storage key is export_download_open,
--      which checks the caller, the tenant, the status and the window, and audits the download.
--   5. The role gate is the database's, as token_issue's is: staff_admin only, for the request AND the download.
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
--     22023 export_unsupported  anything but scope 'full' and format 'csv' (the table's wider check stays for later slices)
--     Idempotent: while the tenant has a queued or running full/csv export, asking again returns THAT job
--     (already_open = true) and writes no second row and no second audit row. Serialised per tenant (advisory lock).
--   export_download_open(p_tenant uuid, p_job uuid) returns (storage_key text, row_count bigint)       portico_app
--     the same three 42501 gates, then
--     22023 export_not_available   unknown job, another tenant's job, or a job that is not complete: ONE answer for all three
--     22023 export_expired         complete, but completed more than one hour ago (the download window)
--     Audits export.downloaded (who, scope, row count). The API streams the file from the returned key and never returns it.
--
-- EXPORT COLUMNS (fixed here so the worker slice cannot widen them silently; flagged: the proposal has not been checked)
--   The export is personal data about the tenant's businesses and the people who wrote to them, so it carries what a
--   tenant needs to hold its own records and leaves out what is internal.
--   businesses.csv   id, legal_name, dba, business_type, naics, contact_name, contact_email, contact_phone, address_line1,
--                    address_line2, city, state, postal_code, website, status, source, claimed (true/false), created_at, updated_at
--   submissions.csv  id, business_id, form key and version, status, submitter_email, submitted_at, reviewed_at, answers (JSON)
--   LEFT OUT on purpose: business.account_id (an internal link; "claimed" says what matters), submission_note (internal staff
--   notes), assigned_to and reviewed_by (staff ids), idempotency_key, claim and session tokens and password hashes, audit
--   rows, uploaded documents and their storage keys, and every IP address.
--
-- ROLLBACK: db/rollback/012_down.sql (byte-exact restore of the table privileges; drops the functions and the columns).
-- 990 is edited in the same commit: two portico_app pins.

begin;

-- ---------------------------------------------------------------------------
-- 1. Columns the worker half will use; the request path may read only failure_code.
-- ---------------------------------------------------------------------------
alter table export_job add column if not exists attempts     int not null default 0;
alter table export_job add column if not exists lease_until  timestamptz;
alter table export_job add column if not exists failure_code text;
do $r$
begin
  if not exists (select 1 from pg_constraint where conrelid = 'export_job'::regclass and conname = 'export_job_failure_code_check') then
    alter table export_job add constraint export_job_failure_code_check
      check (failure_code is null or failure_code in ('storage_error', 'source_error', 'attempts_exhausted', 'internal'));
  end if;
end $r$;

-- ---------------------------------------------------------------------------
-- 2. Privileges. 002 granted portico_app select/insert/update/delete on every staff table; this table is now written only
--    through definer functions and read only through a column list that leaves the storage key out.
-- ---------------------------------------------------------------------------
revoke all on export_job from portico_app;
grant select (id, tenant_id, requested_by, scope, format, filter, status, row_count, created_at, completed_at, failure_code)
  on export_job to portico_app;
grant select, insert on export_job to portico_definer;      -- export_request, export_download_open

-- ---------------------------------------------------------------------------
-- 3. export_request
-- ---------------------------------------------------------------------------
create or replace function export_request(p_tenant uuid, p_scope text, p_format text)
returns table (job_id uuid, status text, created_at timestamptz, already_open boolean)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_role    text;
  v_id      uuid;
  v_status  text;
  v_created timestamptz;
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

  -- One open full export per tenant: two admins clicking at once get the same job.
  perform pg_advisory_xact_lock(hashtextextended('export_request:' || p_tenant::text, 0));
  select j.id, j.status, j.created_at into v_id, v_status, v_created
  from export_job j
  where j.tenant_id = p_tenant and j.scope = 'full' and j.format = 'csv' and j.status in ('queued', 'running')
  order by j.created_at
  limit 1;
  if found then
    return query select v_id, v_status, v_created, true;
    return;
  end if;

  insert into export_job (tenant_id, requested_by, scope, format)
  values (p_tenant, app_staff(), 'full', 'csv')
  returning id, status, created_at into v_id, v_status, v_created;

  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'staff', app_staff(), 'export.requested', 'export_job', v_id,
          jsonb_build_object('scope', 'full', 'format', 'csv'));

  return query select v_id, v_status, v_created, false;
end $fn$;

-- ---------------------------------------------------------------------------
-- 4. export_download_open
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

  -- Unknown, another tenant's, and not-yet-complete are ONE answer: the caller learns nothing about jobs it cannot download.
  select j.id, j.scope, j.format, j.storage_key, j.row_count, j.completed_at into v_job
  from export_job j
  where j.id = p_job and j.tenant_id = p_tenant and j.status = 'complete' and j.storage_key is not null;
  if not found then
    raise exception 'export_not_available' using errcode = '22023';
  end if;
  if v_job.completed_at is null or v_job.completed_at < now() - interval '1 hour' then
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
