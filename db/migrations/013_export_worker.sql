-- Portico 013: full export (flow 5), WORKER SIDE. The request side is 012 (docs/reviews/W5-prerequisites.md, W5.1-round3.md); this file is what turns a
-- queued job into a finished one. Nothing here is reachable from the request path: every function below is executable by portico_scanner ONLY
-- (the process that already holds no table privilege and no session: --role scanner, ConnectionStrings:Scanner; 012's header says "the worker half
-- follows once 011 has created portico_scanner"). 990 pins them; portico_app, portico_auth and PUBLIC hold none of them.
--
-- THE JOB'S LIFE (every step is one of the functions below, every step is audited with actor_type 'system', and the audit row never carries a key)
--   queued   --export_claim-->     running (attempts + 1, lease_until = now + lease)       export.started
--   running  --export_renew_lease--> running (lease_until moves forward; no audit row: it is a heartbeat)
--   running  --export_complete-->  complete (storage_key, row_count, completed_at)          export.completed
--   running  --export_fail-->      failed (failure_code storage_error | source_error | internal)      export.failed
--   running with an EXPIRED lease --export_claim--> running again (attempts + 1)  [a crashed or stalled worker]; after 3 attempts the next claim
--            marks it failed / attempts_exhausted instead (export.failed). 012's request rule still abandons a job whose lease has run out when
--            a new request arrives; whichever comes first wins and the other finds the job already closed.
--
-- THE FENCE. attempts IS THE FENCING TOKEN: export_claim returns it, and renew, both page reads, complete and fail must present it. A worker whose lease
-- ran out and whose job was claimed again presents an old attempt number and is refused (22023 export_lease_lost), so a re-claimed job NEVER produces two
-- completed files and a slow first worker can neither complete nor read on. A page read also needs the lease to be live: a worker that has stopped
-- renewing is cut off by the database, not by its own good manners.
--   export_complete is idempotent: the same call repeated after it succeeded (the worker lost the reply) answers 'already_complete' and changes nothing.
--
-- CLAIMING. export_claim takes the oldest claimable job of ONE tenant with FOR UPDATE SKIP LOCKED: two workers (or one worker twice) asking at the same moment
-- never get the same job, and a job whose row another transaction holds is skipped, not waited for. Claimable = queued, or running with a lease that has run out. A job
-- with a LIVE lease is never claimable (the "lease ignored" mutant in db/tests/export_013_mutants.sh). export_tenants_with_work() tells the worker which
-- tenants have anything claimable, in one call (the same shape as 011's list_tenants_with_pending: it walks the tenants under the caller's own tenant setting, which
-- the scanner connection leaves empty, and gives the setting back).
--
-- TENANT ISOLATION, THREE WALLS. (1) every function but export_tenants_with_work calls assert_session_tenant(p_tenant): the connection the worker opened for a
-- tenant cannot ask about another; (2) every statement names the tenant (j.tenant_id = p_tenant, b.tenant_id = p_tenant, s.tenant_id = p_tenant); (3) the new policies
-- below let portico_definer see export_job rows of the SESSION tenant only, and 008's definer policies do the same for business, submission and form_definition.
--
-- THE PAGES ARE THE COLUMN ALLOW-LIST. 012's header fixes the export's columns "so the worker slice cannot widen them silently"; here they are the RETURN
-- COLUMNS of the two page functions, and db/tests/export_worker_013_test.sql [G*] compares them with that list:
--   export_businesses_page   id, legal_name, dba, business_type, naics, contact_name, contact_email, contact_phone, address_line1, address_line2, city, state,
--                            postal_code, website, status, source, claimed (account_id is not null: the account id itself is not exported), created_at, updated_at
--   export_submissions_page  id, business_id, form_key, form_version, status, submitter_email, submitted_at, reviewed_at, answers (the submitted data as JSON text)
--   LEFT OUT, as in 012: account_id, submission_note, assigned_to, reviewed_by, idempotency_key, payload_hash, tokens, password hashes, audit rows, uploaded
--   documents and their storage keys, every IP address.
-- Pages are keyset pages on id (id > p_after, order by id, at most 1000 rows, default 500): each row appears at most once, and a row added while the export
-- runs may or may not be in it (an export is not a snapshot; the file says when it was made through the job's completed_at).
--
-- row_count is the number of DATA rows written to BOTH files (businesses + submissions), reported by the worker and range-checked here; the test
-- reconciles it against count(*) of the two tables.
--
-- THE KEY. export_complete accepts exactly exports/<tenant>/<job>.zip: the key is derived from the tenant and the job, not chosen by the worker. The file is ONE ZIP
-- (supervisor decision 8, 27 Nov) holding businesses.csv, submissions.csv and manifest.csv (the per-file counts), each UTF-8 with a byte-order mark; the download is one link
-- (StaffExportsEndpoints). 012's download function checks the tenant prefix again.
--
-- PRIVILEGES (column level, as 012 did for the request side). The definer already held: INSERT (tenant_id, requested_by, scope, format); SELECT (id, tenant_id,
-- requested_by, scope, format, status, storage_key, row_count, created_at, completed_at, lease_until, opens, failure_code, attempts: 012 grants the last two for the cap); UPDATE
-- (status, failure_code, opens). This file adds:
--     SELECT purged_at                                              UPDATE storage_key, row_count, completed_at, lease_until, attempts, purged_at
-- and two policies for portico_definer on export_job (the table's own staff_only policy needs a STAFF actor, and the worker has none): definer_select and
-- definer_update, both tenant_id = app_tenant() AND app_actor_type() = 'none': they are the WORKER's alone (the scanner connection sets no actor), so a
-- session that carries a staff or business actor gets nothing from them. The request path's rights on export_job are not touched.
--
-- RETENTION (W5.3, PILOT-READINESS gap 26). A finished export is a file of the whole book of one tenant, downloadable for an hour: it must not outlive that. Four functions,
-- scanner-only like the rest, give the sweep in the scanner process (ExportPurger) its questions; the files themselves are deleted by the process, never by the database:
--   export_purge_tenants()                  the tenants that have a candidate (a walk like export_tenants_with_work, over the partial index below): the sweep lists the
--                                            directory of no other tenant.
--   export_purge_candidates(tenant, limit, after)  the jobs whose ZIP may go, in id order after the cursor (a keyset page: a candidate the sweep had to refuse cannot hold back the ones
--                                            after it): complete and completed over an hour ago (the download window, the same hour export_download_open enforces: nothing a user can
--                                            still download is ever a candidate), or failed, created over an hour ago AND whose last lease ran out over 15 minutes ago (a worker that was cut off may have left a file, and a stalled one may still rename it into place); in both
--                                            cases purged_at is null. A RUNNING job is never a candidate, however stalled: its worker may still revive, rename its file into place and
--                                            complete, and a file deleted and marked before that would then never be purged or audited. export_claim already turns a running job whose
--                                            attempts are used up into a failed one (attempts_exhausted), and the failed arm covers it from there.
--   export_purge_mark(tenant, job, deleted) the database re-decides (a job that is not a candidate is refused, export_not_purgeable), sets purged_at, and writes ONE audit row for a
--                                            complete job (system actor, the status only, never a key): export.purged when the sweep really deleted a file, export.purge_file_absent when
--                                            there was none (so no purged complete job is without an audit row). Idempotent: a second mark answers already_purged and writes nothing.
--                                            A failed job with no file to delete is marked without an audit row: nothing was purged.
--   export_part_purgeable(tenant, names)    which of the <job>.<attempt>.zip.part names the sweep found may be deleted: exactly that shape, a job of THIS tenant, and not the
--                                            running attempt of a job whose lease is live or ran out less than 15 minutes ago. A name of any other shape, or of a job this tenant
--                                            does not have, is never returned: the sweep deletes only what the database names.
-- WHAT THE FAILED ARM'S GRACE DOES NOT CLOSE (W5.5). A worker checks its lease just before it renames <job>.<attempt>.zip.part to <job>.zip, and the job can be failed (attempts_exhausted, by the
-- next claim) and purged while that worker is stalled between the check and the rename. The grace (15 minutes after the last lease ran out, kept by export_claim for this) narrows that window
-- to a stall longer than the grace; it does not close it: a worker suspended for longer (a paused VM, a stopped process) can still put its file in place after the job is marked purged, and
-- nothing visits a purged job again. Closing it would take a database-named check for stray <job>.zip files of failed or purged jobs, which needs every tenant with a purged job visited; it is
-- not built (recorded for later).
-- The download of a purged export is the download of an expired one: complete jobs are purged only once they are past the window, so export_download_open already answers
-- 22023 export_expired (the API's 410) before and after the file is gone; purged_at is the sweep's own bookkeeping and is not read on the request path.
-- THE CONSTANTS. The 1 hour window (012's export_download_open; here c_window in candidates and mark), the 15 minute grace (012's export_request c_abandon_after; here c_grace in
-- export_part_purgeable and in the failed arm of candidates, mark and tenants) and the attempt limit (c_max_attempts in export_claim ONLY: the retention functions do not restate it) are each written where they are used;
-- db/tests/export_retention_013_test.sql [K1]-[K3] read them out of the function texts and fail if they drift apart.
--
-- THE PAGE INDEXES. On a database that already holds data, create the two indexes below CONCURRENTLY by hand BEFORE applying this file (a plain CREATE INDEX blocks writes to business and
-- submission while it builds; this file runs in a transaction, where CONCURRENTLY is not allowed):
--     create index concurrently if not exists business_tenant_id_idx on business (tenant_id, id);
--     create index concurrently if not exists submission_tenant_id_idx on submission (tenant_id, id);
-- the CREATE INDEX IF NOT EXISTS here is then a no-op. The page functions run  where tenant_id = $1 and id > $after order by id limit N  on business and submission, which had no index on
-- (tenant_id, id): every page would sort the tenant's whole book. 013 creates business (tenant_id, id) and submission (tenant_id, id); a missing
-- cursor is turned into the nil uuid BEFORE the query (p_after := coalesce(...)), so the query itself is a plain  id > $after  range and even a generic (cached) plan runs it as an
-- index CONDITION (a coalesce inside the query made it a filter: the plan read the tenant's rows from the start and threw the earlier ones away; db/tests/export_worker_013_test.sql
-- [N2] fails if either page function's text goes back to that). NIL UUID: id > nil never returns a row whose id IS the nil uuid; ids come from gen_random_uuid() (version 4),
-- which never produces it, and a row planted with that id would be missing from every export. artifacts/w5/w5.2/explain-pages.sh seeds a
-- multi-tenant dataset and commits the EXPLAIN (ANALYZE) showing an index scan per page.
--
-- THE KEY IS BOUND TO THE ROW. export_job_storage_key_check: a row a worker ran (attempts > 0) can hold no storage_key but exports/<its tenant>/<its id>.zip, the one
-- key export_complete derives. NOT VALID (enforced for every new or changed row) and validated in a separate transaction at the end. Rows with attempts = 0 never ran
-- in a worker: 012's own suite plants such rows with arbitrary keys to prove export_download_open's prefix check, so the check leaves them to it.
--
-- RE-RUNNING 012. 012 revokes everything the definer holds on export_job before it grants its own list: 013 must run AFTER any re-run of 012 (the migration runner applies
-- the files in order, 013 after 012, so a normal migrate is safe; a hand re-apply of 012 alone drops 013's grants, policies' privileges and the worker stops until 013 is re-applied).
--
-- ROLLBACK: db/rollback/013_down.sql (newest first: 013_down, 012_down, 990_down, 011_down, 010_down), tested by db/tests/rollback_013_check.sh; the previous 990 is
-- db/rollback/990_before_013.sql. Files already written by a worker are not in the database: delete the objects under the export store's exports/ prefix first.
begin;

-- ---------------------------------------------------------------------------
-- 1. Privileges and policies for the definer
-- ---------------------------------------------------------------------------
-- purged_at: when the sweep deleted (or found nothing to delete for) this job's file. Nothing on the request path reads it: portico_app's column list (012) does not name it.
alter table export_job add column if not exists purged_at timestamptz;
grant select (purged_at) on export_job to portico_definer;
grant update (storage_key, row_count, completed_at, lease_until, attempts, purged_at) on export_job to portico_definer;

do $r$
begin
  if exists (select 1 from pg_policies where schemaname = 'public' and tablename = 'export_job' and policyname = 'definer_select') then
    alter policy definer_select on export_job to portico_definer using (tenant_id = app_tenant() and app_actor_type() = 'none');
  else
    create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant() and app_actor_type() = 'none');
  end if;
  if exists (select 1 from pg_policies where schemaname = 'public' and tablename = 'export_job' and policyname = 'definer_update') then
    alter policy definer_update on export_job to portico_definer
      using (tenant_id = app_tenant() and app_actor_type() = 'none') with check (tenant_id = app_tenant() and app_actor_type() = 'none');
  else
    create policy definer_update on export_job for update to portico_definer
      using (tenant_id = app_tenant() and app_actor_type() = 'none') with check (tenant_id = app_tenant() and app_actor_type() = 'none');
  end if;
end $r$;

-- The page cursor's index (see the header): a page is an index range scan.
create index if not exists business_tenant_id_idx on business (tenant_id, id);
create index if not exists submission_tenant_id_idx on submission (tenant_id, id);
-- The retention sweep reads the rows not yet purged, per tenant, in id order after a cursor (export_purge_candidates: where tenant_id = $1 and purged_at is null and id > $2 order by id):
-- a partial index on (tenant_id, id) is that query's own order, so it is a range scan with no sort, the size of the unpurged rows however many exports a tenant has made
-- (artifacts/w5/w5.2/explain-pages.sh shows the plan; on a populated database create it CONCURRENTLY by hand first, as the header says for the two above). An earlier draft of this
-- migration built it on (tenant_id, created_at): a database that has that one gets it replaced.
do $r$
begin
  if exists (select 1 from pg_indexes where schemaname = 'public' and indexname = 'export_job_unpurged_idx' and indexdef not like '%(tenant_id, id)%') then
    drop index export_job_unpurged_idx;
  end if;
end $r$;
create index if not exists export_job_unpurged_idx on export_job (tenant_id, id) where purged_at is null;

-- The key is bound to the row (see the header). NOT VALID here, validated in its own transaction at the end of the file.
do $r$
begin
  if not exists (select 1 from pg_constraint where conrelid = 'export_job'::regclass and conname = 'export_job_storage_key_check') then
    alter table export_job add constraint export_job_storage_key_check
      check (storage_key is null or attempts = 0 or storage_key = 'exports/' || tenant_id::text || '/' || id::text || '.zip') not valid;
  end if;
end $r$;

-- ---------------------------------------------------------------------------
-- 2. export_tenants_with_work: which tenants have a job to claim
-- ---------------------------------------------------------------------------
create or replace function export_tenants_with_work()
returns table (tenant_id uuid)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_prev text := coalesce(current_setting('app.tenant_id', true), '');
  v_ids uuid[];
  v_t uuid;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  select coalesce(array_agg(t.id order by t.id), '{}') into v_ids from tenant t;
  foreach v_t in array v_ids loop
    perform set_config('app.tenant_id', v_t::text, true);
    if exists (select 1 from export_job j
               where j.tenant_id = v_t and j.scope = 'full' and j.format = 'csv'
                 and (j.status = 'queued' or (j.status = 'running' and coalesce(j.lease_until, j.created_at) < now()))) then
      tenant_id := v_t;
      return next;
    end if;
  end loop;
  perform set_config('app.tenant_id', v_prev, true);
end $fn$;

-- ---------------------------------------------------------------------------
-- 3. export_claim
-- ---------------------------------------------------------------------------
create or replace function export_claim(p_tenant uuid, p_lease_seconds integer default 120)
returns table (job_id uuid, attempt integer, lease_expires_at timestamptz)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_max_attempts constant integer := 3;                                   -- the ONE place the attempt limit is named
  v_lease  integer := least(greatest(coalesce(p_lease_seconds, 120), 10), 900);   -- the database's own bounds: 10 s to 15 min
  v_job    record;
  v_until  timestamptz;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);

  loop
    select j.id, j.attempts into v_job
    from export_job j
    where j.tenant_id = p_tenant and j.scope = 'full' and j.format = 'csv'
      and (j.status = 'queued' or (j.status = 'running' and coalesce(j.lease_until, j.created_at) < now()))
    order by j.created_at, j.id
    limit 1
    for update skip locked;
    if not found then return; end if;

    if v_job.attempts >= c_max_attempts then
      -- lease_until is KEPT: it is when the last attempt's lease ran out, and the retention grace of the failed arm counts from it (a stalled worker may still rename its file into place
      -- until then; with it nulled the grace would fall back to created_at and be no grace at all).
      update export_job j set status = 'failed', failure_code = 'attempts_exhausted' where j.id = v_job.id;
      insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
      values (p_tenant, 'system', 'export.failed', 'export_job', v_job.id, jsonb_build_object('failure_code', 'attempts_exhausted', 'attempts', v_job.attempts));
      continue;   -- the next claimable job, if any
    end if;

    v_until := now() + make_interval(secs => v_lease);
    update export_job j set status = 'running', attempts = j.attempts + 1, lease_until = v_until where j.id = v_job.id;
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'export.started', 'export_job', v_job.id, jsonb_build_object('attempt', v_job.attempts + 1));
    return query select v_job.id, v_job.attempts + 1, v_until;
    return;
  end loop;
end $fn$;

-- ---------------------------------------------------------------------------
-- 4. export_renew_lease
-- ---------------------------------------------------------------------------
create or replace function export_renew_lease(p_tenant uuid, p_job uuid, p_attempt integer, p_lease_seconds integer default 120)
returns boolean
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  update export_job j
     set lease_until = now() + make_interval(secs => least(greatest(coalesce(p_lease_seconds, 120), 10), 900))
   where j.id = p_job and j.tenant_id = p_tenant and j.status = 'running' and j.attempts = p_attempt;
  return found;     -- false: the job is not this worker's any more (closed, or claimed again)
end $fn$;

-- ---------------------------------------------------------------------------
-- 5. the two page reads
-- ---------------------------------------------------------------------------
create or replace function export_businesses_page(p_tenant uuid, p_job uuid, p_attempt integer, p_after uuid default null, p_limit integer default 500)
returns table (id uuid, legal_name text, dba text, business_type text, naics text, contact_name text, contact_email text, contact_phone text,
               address_line1 text, address_line2 text, city text, state text, postal_code text, website text, status text, source text,
               claimed boolean, created_at timestamptz, updated_at timestamptz)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  if not exists (select 1 from export_job j
                 where j.id = p_job and j.tenant_id = p_tenant and j.status = 'running' and j.attempts = p_attempt and j.lease_until > now()) then
    raise exception 'export_lease_lost' using errcode = '22023';
  end if;
  p_after := coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid);   -- no cursor = before every id: the query below is then a plain "id > parameter" range, which a cached plan runs as an index condition
  return query
    select b.id, b.legal_name, b.dba, b.business_type, b.naics, b.contact_name, b.contact_email::text, b.contact_phone,
           b.address_line1, b.address_line2, b.city, b.state, b.postal_code, b.website, b.status, b.source,
           (b.account_id is not null), b.created_at, b.updated_at
    from business b
    where b.tenant_id = p_tenant and b.id > p_after
    order by b.id
    limit least(greatest(coalesce(p_limit, 500), 1), 1000);
end $fn$;

create or replace function export_submissions_page(p_tenant uuid, p_job uuid, p_attempt integer, p_after uuid default null, p_limit integer default 500)
returns table (id uuid, business_id uuid, form_key text, form_version integer, status text, submitter_email text,
               submitted_at timestamptz, reviewed_at timestamptz, answers text)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  if not exists (select 1 from export_job j
                 where j.id = p_job and j.tenant_id = p_tenant and j.status = 'running' and j.attempts = p_attempt and j.lease_until > now()) then
    raise exception 'export_lease_lost' using errcode = '22023';
  end if;
  p_after := coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid);
  return query
    select s.id, s.business_id, f.key, s.form_version, s.status, s.submitter_email::text, s.submitted_at, s.reviewed_at, s.data::text
    from submission s
    join form_definition f on f.id = s.form_definition_id and f.tenant_id = p_tenant
    where s.tenant_id = p_tenant and s.id > p_after
    order by s.id
    limit least(greatest(coalesce(p_limit, 500), 1), 1000);
end $fn$;

-- ---------------------------------------------------------------------------
-- 6. export_complete and export_fail
-- ---------------------------------------------------------------------------
create or replace function export_complete(p_tenant uuid, p_job uuid, p_attempt integer, p_storage_key text, p_row_count bigint)
returns text
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_job record;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  if p_row_count is null or p_row_count < 0 then
    raise exception 'export_bad_count' using errcode = '22023';
  end if;
  -- The key is derived, never chosen: the tenant and the job name the one file 012's download function will accept.
  if p_storage_key is distinct from 'exports/' || p_tenant::text || '/' || p_job::text || '.zip' then
    raise exception 'export_bad_key' using errcode = '22023';
  end if;

  select j.status, j.attempts, j.storage_key into v_job from export_job j where j.id = p_job and j.tenant_id = p_tenant for update;
  if not found then
    raise exception 'export_not_available' using errcode = '22023';
  end if;
  if v_job.status = 'complete' and v_job.storage_key = p_storage_key and v_job.attempts = p_attempt then
    return 'already_complete';                                   -- the same completion, repeated: nothing changes, nothing is audited twice
  end if;
  if v_job.status <> 'running' or v_job.attempts <> p_attempt then
    raise exception 'export_lease_lost' using errcode = '22023';
  end if;

  update export_job j
     set status = 'complete', storage_key = p_storage_key, row_count = p_row_count, completed_at = now(), lease_until = null
   where j.id = p_job;
  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
  values (p_tenant, 'system', 'export.completed', 'export_job', p_job, jsonb_build_object('row_count', p_row_count, 'attempt', p_attempt));
  return 'completed';
end $fn$;

create or replace function export_fail(p_tenant uuid, p_job uuid, p_attempt integer, p_code text)
returns text
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  v_job record;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  if p_code is null or p_code not in ('storage_error', 'source_error', 'internal') then
    raise exception 'export_bad_code' using errcode = '22023';      -- attempts_exhausted, abandoned and legacy are the database's own words
  end if;

  select j.status, j.attempts, j.failure_code into v_job from export_job j where j.id = p_job and j.tenant_id = p_tenant for update;
  if not found then
    raise exception 'export_not_available' using errcode = '22023';
  end if;
  if v_job.status = 'failed' and v_job.failure_code = p_code and v_job.attempts = p_attempt then
    return 'already_failed';
  end if;
  if v_job.status <> 'running' or v_job.attempts <> p_attempt then
    raise exception 'export_lease_lost' using errcode = '22023';
  end if;

  update export_job j set status = 'failed', failure_code = p_code, lease_until = null where j.id = p_job;
  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
  values (p_tenant, 'system', 'export.failed', 'export_job', p_job, jsonb_build_object('failure_code', p_code, 'attempt', p_attempt));
  return 'failed';
end $fn$;

-- ---------------------------------------------------------------------------
-- 6b. Retention (see the header): the four questions of the sweep
-- ---------------------------------------------------------------------------
-- Round 1 of W5.3 had candidates(uuid, integer): a new argument list makes a SECOND function, so the old one is dropped first.
drop function if exists export_purge_candidates(uuid, integer);

create or replace function export_purge_candidates(p_tenant uuid, p_limit integer default 200, p_after uuid default null)
returns table (job_id uuid, status text)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_window constant interval := interval '1 hour';   -- the download window (export_download_open's hour): the purge starts where the download ends
  c_grace  constant interval := interval '15 minutes';   -- a failed job's last lease ended at least this long ago (a stalled worker may still rename its file into place)
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  p_after := coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid);   -- no cursor = before every id
  return query
    select j.id, j.status
    from export_job j
    where j.tenant_id = p_tenant and j.purged_at is null and j.id > p_after
      and ((j.status = 'complete' and j.completed_at < now() - c_window)
        or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace))
    order by j.id
    limit least(greatest(coalesce(p_limit, 200), 1), 1000);
end $fn$;

create or replace function export_purge_mark(p_tenant uuid, p_job uuid, p_deleted boolean)
returns text
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_window constant interval := interval '1 hour';
  c_grace  constant interval := interval '15 minutes';
  v_job record;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);

  select j.status, j.purged_at,
         ((j.status = 'complete' and j.completed_at < now() - c_window)
       or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace)) as purgeable
    into v_job
  from export_job j where j.id = p_job and j.tenant_id = p_tenant for update;
  if not found then
    raise exception 'export_not_available' using errcode = '22023';
  end if;
  if v_job.purged_at is not null then
    return 'already_purged';                                   -- repeated: nothing changes, nothing is audited twice
  end if;
  if not v_job.purgeable then
    raise exception 'export_not_purgeable' using errcode = '22023';   -- the database decides, not the sweep
  end if;

  update export_job j set purged_at = now() where j.id = p_job;
  if p_deleted then
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'export.purged', 'export_job', p_job, jsonb_build_object('status', v_job.status));
  elsif v_job.status = 'complete' then
    -- a complete job HAD a file once: say that it was already gone, so no purged complete job is without an audit row
    insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
    values (p_tenant, 'system', 'export.purge_file_absent', 'export_job', p_job, jsonb_build_object('status', v_job.status));
  end if;
  return 'purged';
end $fn$;

create or replace function export_part_purgeable(p_tenant uuid, p_names text[])
returns setof text
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_grace constant interval := interval '15 minutes';
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  if coalesce(array_length(p_names, 1), 0) > 1000 then
    raise exception 'too_many_names' using errcode = '22023';
  end if;
  return query
    select n.name
    from unnest(coalesce(p_names, array[]::text[])) as n(name)
    -- THE CASTS ARE BEHIND THE NAME TEST. Postgres may evaluate the conditions of a WHERE in any order, so a bare  name ~ ... and substr(name, 1, 36)::uuid = ...  can raise on a name
    -- that the test would have refused; a CASE is evaluated in order. A name that is not <uuid>.<attempt>.zip.part never reaches substr(...)::uuid or split_part(...)::integer.
    where case when n.name ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.[0-9]{1,9}\.zip\.part$'
               then exists (select 1 from export_job j where j.tenant_id = p_tenant and j.id = substr(n.name, 1, 36)::uuid)
                and not exists (select 1 from export_job j
                                where j.tenant_id = p_tenant and j.id = substr(n.name, 1, 36)::uuid and j.status = 'running'
                                  and j.attempts <= split_part(n.name, '.', 2)::integer
                                  and coalesce(j.lease_until, j.created_at) > now() - c_grace)
               else false end;
end $fn$;

create or replace function export_purge_tenants()
returns table (tenant_id uuid)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_window constant interval := interval '1 hour';
  c_grace  constant interval := interval '15 minutes';
  v_prev text := coalesce(current_setting('app.tenant_id', true), '');
  v_ids uuid[];
  v_t uuid;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  select coalesce(array_agg(t.id order by t.id), '{}') into v_ids from tenant t;
  foreach v_t in array v_ids loop
    perform set_config('app.tenant_id', v_t::text, true);
    -- the same two arms as export_purge_candidates, over the partial index export_job_unpurged_idx on (tenant_id, id) where purged_at is null
    if exists (select 1 from export_job j
               where j.tenant_id = v_t and j.purged_at is null
                 and ((j.status = 'complete' and j.completed_at < now() - c_window)
                   or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace))) then
      tenant_id := v_t;
      return next;
    end if;
  end loop;
  perform set_config('app.tenant_id', v_prev, true);
end $fn$;

-- ---------------------------------------------------------------------------
-- 7. Owners: portico_definer owns, PUBLIC executes nothing. WHO executes is decided in 990 (portico_scanner, all eleven).
-- ---------------------------------------------------------------------------
do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'export_tenants_with_work()'::regprocedure,
    'export_claim(uuid, integer)'::regprocedure,
    'export_renew_lease(uuid, uuid, integer, integer)'::regprocedure,
    'export_businesses_page(uuid, uuid, integer, uuid, integer)'::regprocedure,
    'export_submissions_page(uuid, uuid, integer, uuid, integer)'::regprocedure,
    'export_complete(uuid, uuid, integer, text, bigint)'::regprocedure,
    'export_fail(uuid, uuid, integer, text)'::regprocedure,
    'export_purge_candidates(uuid, integer, uuid)'::regprocedure,
    'export_purge_mark(uuid, uuid, boolean)'::regprocedure,
    'export_part_purgeable(uuid, text[])'::regprocedure,
    'export_purge_tenants()'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('alter function %s set search_path = pg_catalog, public, pg_temp', f);
    execute format('revoke all on function %s from public', f);
  end loop;
end $r$;

commit;

-- ---------------------------------------------------------------------------
-- 8. Validate the key check, in a SEPARATE transaction (a validation must not hold the migration's locks). Rows a worker ran (attempts > 0) are the only ones it constrains,
--    and none exists before 013, so it cannot fail on a first apply.
-- ---------------------------------------------------------------------------
begin;
alter table export_job validate constraint export_job_storage_key_check;
commit;
