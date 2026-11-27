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
--      the same job id (db/tests/export_legacy_and_concurrency_check.sh, part B).
--   7b. BOTH CAPS ARE THE DATABASE'S AND ATOMIC (W5.1 rounds 2 and 3). export_request counts the tenant's export_job rows of the last 24 hours,
--      after the abandon rule and in the insert's own transaction, against p_max_per_24h (default 3), and raises 22023
--      export_rate_limited. A repeat of a job that is OPEN is not a new export and is never refused.
--        - SYSTEM FAILURES DO NOT COUNT (W5.2 round 1): only jobs with failure_code null (made, open or finished), 'legacy' or 'abandoned' are counted, so exports the
--          WORKER failed for the system's reasons (storage_error, source_error, internal, attempts_exhausted) never lock a tenant out of asking again. 'abandoned' counts only while NO
--          worker ever claimed the job (attempts = 0, W5.3): it is then written by this function itself for a job nobody picked up, and a refused request rolls that abandon back
--          (the X18 rule of round 3 stands). A job a worker did claim and then lost to a lapsed lease is the system's failure and does not count. (Known limit: with the scanner
--          process down, queued jobs are abandoned unclaimed and keep counting, so a tenant can still reach its cap without a file; the cap is 24 hours.)
--        - READ COMMITTED ONLY: export_request raises 0A000 export_requires_read_committed in any other isolation level (its recount must see every committed row).
--        - THE CEILINGS ARE THE DATABASE'S OWN: the caller's number is clamped to 1..20 (requests) and 1..50 (opens) INSIDE the functions
--          (least(..., 20), least(..., 50)), so a caller that names a million still gets 20 and 50. The API clamps too, but is not trusted for it.
--        - DETAIL (and HINT, which is what a .NET client can read) carries the seconds until the (made - cap + 1)th OLDEST counted job leaves the window: with 3 jobs made and a cap of 2, TWO
--          must leave before one more is allowed, so the wait is until the second oldest does, not the oldest.
--        - A REQUEST REFUSED BY THE CAP ROLLS BACK ITS ABANDON UPDATE: the exception aborts the transaction, so a stale queued job that the
--          request would have marked abandoned stays queued (a refused request changes nothing; [X18b]).
--        - TWO SESSIONS AT A CAP OF 1 MAKE ONE ROW: the partial unique index serialises them (the loser waits, then sees the winner's open
--          job and returns it). THE WINDOW THAT WAS HERE (closed by 013's worker half): that holds only while the winner's job is still OPEN when the loser wakes.
--          If a worker finished it between the winner's commit and the loser waking, the loser's insert succeeded and the cap was exceeded by one. export_request now
--          COUNTS AGAIN AFTER THE INSERT and raises export_rate_limited if its own row took the tenant past the cap (the raise rolls the insert back), so the cap holds
--          whatever the worker does in between. db/tests/export_legacy_and_concurrency_check.sh part D proves two sessions with no worker;
--          db/tests/export_worker_013_check.sh part W proves it with the first job completed between the two requests.
--      export_download_open locks the job row (for update), compares the job's `opens` count with p_max_opens (default 5), and raises 22023
--      export_open_limit. THE OPEN CAP IS THE `opens` COLUMN of the job row, written in the SAME transaction as the export.downloaded audit row
--      (so a rolled-back open, such as a missing file, leaves neither), never readable on the request path; it is not a count of audit rows,
--      so the definer needs no read of audit_event.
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
--   export_request(p_tenant uuid, p_scope text, p_format text, p_max_per_24h integer default 3)
--       returns (job_id uuid, status text, created_at timestamptz, already_open boolean)      portico_app
--     42501 not_authenticated   not a staff session, or the staff user is not an ACTIVE member of p_tenant
--     42501 insufficient_role   an active staff member below staff_admin
--     42501 tenant_mismatch     p_tenant is not the session's tenant (assert_session_tenant)
--     22023 export_unsupported  anything but scope 'full' and format 'csv'
--     22023 export_rate_limited p_max_per_24h (at most 20) new exports already made in the last 24 hours (DETAIL: seconds until the (made - cap + 1)th oldest leaves the window)
--     Idempotent: while the tenant has an open (queued, or running with a live lease) full/csv export, asking again returns THAT job
--     (already_open = true), makes no second row, and audits export.request_reused (who asked, and whose job it is).
--   export_download_open(p_tenant uuid, p_job uuid, p_max_opens integer default 5) returns (storage_key text, row_count bigint)   portico_app
--     the same three 42501 gates, then
--     22023 export_not_available   unknown job, another tenant's job, a job that is not complete, a key that is not under
--                                  exports/<this tenant>/, or a completed_at in the future: ONE answer for all of them
--     22023 export_expired         complete, but completed more than one hour ago (the download window)
--     22023 export_open_limit      the job has already been opened p_max_opens (at most 50) times (the API answers 429, with no Retry-After: request a new export)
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
-- columns, the marker table and its pin rows). DELETE THE EXPORT FILES FIRST (the objects under the store's exports/ prefix): the
-- rollback removes the rows that name them, and nothing else would. A DOWN RESETS THE ONE-SHOT CLEANUP: it drops export_migration_marker,
-- so a later 012 runs the legacy cleanup AGAIN (rollback_012_check step 5 plants a legacy-shaped row after a down and asserts exactly that).
--
-- export_migration_marker IS A DELIBERATE EXCEPTION to the rule that every table is tenant-scoped with row-level security: it has no tenant, it
-- records that a migration ran, no application role is granted anything on it, and only the owner (the migration) reads or writes it.
--
-- MERGED ONTO 011 (W5.2; the real numbers and every resolution are in artifacts/w5/w5.2/MERGE-RESOLUTIONS.md). The earlier note here gave counts for W1's 011
-- (portico_app 12, scanner 6, S1a 33, E2 12); the merged tree with W2's 011 and this file has portico_app 13 pins, portico_auth 14, definer_008 S1a 35 and S5c 18, and 013
-- adds seven scanner pins. The rollback order is 013_down, 012_down, 990_down, 011_down, 010_down; rollback_011_check step 2 is 012_down (after 013_down), 990_down, 011_down,
-- 990_before_011, and its step 5 is 011, 012, 013, 990. db/rollback/990_before_012.sql is the MERGED 990 minus every export pin line.
--
-- NOT VALID, said plainly: a NOT VALID check is enforced for every INSERT and for every UPDATE of a row, including a row that was already
-- in the table. An old row that violates scope/format therefore cannot be UPDATEd at all until it is fixed or deleted (a legacy row is
-- already failed and nothing updates it). db/rollback/990_before_012.sql is 990 as it was before this migration, to re-apply after the down.
-- 990 is edited in the same commit: two portico_app pins.

begin;

-- ---------------------------------------------------------------------------
-- 0. A durable marker for the one-time cleanup (section 2). The cleanup used to be keyed on "failure_code does not exist yet", which a
--    half-applied or hand-patched database can defeat; this table says in so many words that it has run. It is the owner's: nothing
--    else is granted on it, and 012_down drops it.
-- ---------------------------------------------------------------------------
create table if not exists export_migration_marker (
  name       text primary key,
  applied_at timestamptz not null default now()
);

-- ---------------------------------------------------------------------------
-- 1. Columns the worker half will use; the request path may read only failure_code.
-- ---------------------------------------------------------------------------
alter table export_job add column if not exists attempts     int not null default 0;
alter table export_job add column if not exists opens        int not null default 0;
alter table export_job add column if not exists lease_until  timestamptz;
alter table export_job add column if not exists failure_code text;
alter table export_job drop constraint if exists export_job_failure_code_check;
alter table export_job add constraint export_job_failure_code_check
  check (failure_code is null or failure_code in ('storage_error', 'source_error', 'attempts_exhausted', 'internal', 'legacy', 'abandoned'));

-- ---------------------------------------------------------------------------
-- 2. Legacy rows, ONCE: nothing written before this migration is trusted to be what it says.
-- ---------------------------------------------------------------------------
do $r$
begin
  if exists (select 1 from export_migration_marker where name = 'legacy_cleanup') then return; end if;

  with fixed as (
    update export_job
       set status = 'failed', storage_key = null, failure_code = 'legacy'
     where storage_key is not null or status in ('queued', 'running', 'complete')
    returning tenant_id)
  insert into audit_event (tenant_id, actor_type, action, entity_type, after)
  select tenant_id, 'system', 'export.legacy_cleanup', 'export_job', jsonb_build_object('rows', count(*))
  from fixed group by tenant_id;

  insert into export_migration_marker (name) values ('legacy_cleanup');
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
grant select (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, created_at, completed_at, lease_until, opens, failure_code, attempts)
  on export_job to portico_definer;   -- failure_code and attempts: the cap counts only the jobs the system did not fail, and an abandoned job only if no worker ever claimed it (W5.2 round 1, W5.3)
grant update (status, failure_code, opens) on export_job to portico_definer;      -- the abandoned-job rule, and the count of opens

-- ---------------------------------------------------------------------------
-- 4b. The round 1 signatures (the caps were not arguments then). CREATE OR REPLACE with a new argument list makes a SECOND function, not a
--     replacement, and the old one has no cap: drop both before the creates.
-- ---------------------------------------------------------------------------
drop function if exists export_request(uuid, text, text);
drop function if exists export_download_open(uuid, uuid);

-- ---------------------------------------------------------------------------
-- 5. export_request
-- ---------------------------------------------------------------------------
create or replace function export_request(p_tenant uuid, p_scope text, p_format text, p_max_per_24h integer default 3)
returns table (job_id uuid, status text, created_at timestamptz, already_open boolean)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
#variable_conflict use_column
declare
  c_abandon_after constant interval := interval '15 minutes';   -- the ONE place the grace is named
  v_role     text;
  v_id       uuid;
  v_status   text;
  v_created  timestamptz;
  v_owner    uuid;
  v_made     bigint;
  v_oldest   timestamptz;
  v_wait     text;
  v_inserted boolean := false;
  v_try      int;
begin
  -- The cap recount below, and the wake-up of a request waiting on the unique index, need to see every COMMITTED row: a repeatable-read or serializable snapshot would
  -- not (W5.2 round 1). Refused outright, not worked around.
  if current_setting('transaction_isolation') <> 'read committed' then
    raise exception 'export_requires_read_committed' using errcode = '0A000';
  end if;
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

  -- A job that is OPEN (after the rule above) is returned, not counted: repeating a request is not a new export.
  select j.id, j.status, j.created_at, j.requested_by into v_id, v_status, v_created, v_owner
  from export_job j
  where j.tenant_id = p_tenant and j.scope = 'full' and j.format = 'csv' and j.status in ('queued', 'running')
  order by j.created_at limit 1;

  if v_id is null then
    -- The cap on NEW exports, counted here, after the abandon rule and in the transaction that inserts: no second request can slip between
    -- the count and the insert (the unique index below also serialises two requests for one tenant).
    select count(*) into v_made from export_job j
    where j.tenant_id = p_tenant and j.created_at > now() - interval '24 hours' and (j.failure_code is null or j.failure_code = 'legacy' or (j.failure_code = 'abandoned' and j.attempts = 0));
    if v_made >= least(greatest(coalesce(p_max_per_24h, 3), 1), 20) then
      -- (made - cap + 1) jobs must leave the window before one more is allowed: the wait is until the (made - cap + 1)th oldest does.
      select j.created_at into v_oldest from export_job j
      where j.tenant_id = p_tenant and j.created_at > now() - interval '24 hours' and (j.failure_code is null or j.failure_code = 'legacy' or (j.failure_code = 'abandoned' and j.attempts = 0))
      order by j.created_at
      offset greatest(v_made - least(greatest(coalesce(p_max_per_24h, 3), 1), 20), 0) limit 1;
      v_wait := greatest(1, ceil(extract(epoch from (v_oldest + interval '24 hours' - now()))))::bigint::text;
      -- The seconds are in DETAIL (the contract) AND in HINT: Npgsql does not hand a client the DETAIL of an error unless "Include Error Detail" is on
      -- (it can carry data, so it is off), and the API reads this number for Retry-After. Found by the exact-seconds API test: without the hint the
      -- header was always the 3600 s fallback.
      raise exception 'export_rate_limited' using errcode = '22023', detail = v_wait, hint = v_wait;
    end if;

    -- One open export per tenant: the partial unique index is the arbiter. If another request won it, take THAT job; the retry covers the
    -- narrow case where that job finished between our insert and our read.
    for v_try in 1 .. 3 loop
      insert into export_job (tenant_id, requested_by, scope, format)
      values (p_tenant, app_staff(), 'full', 'csv')
      on conflict do nothing
      returning id, status, created_at into v_id, v_status, v_created;
      if v_id is not null then v_inserted := true; exit; end if;

      select j.id, j.status, j.created_at, j.requested_by into v_id, v_status, v_created, v_owner
      from export_job j
      where j.tenant_id = p_tenant and j.scope = 'full' and j.format = 'csv' and j.status in ('queued', 'running')
      order by j.created_at limit 1;
      exit when v_id is not null;
    end loop;
    if v_id is null then
      raise exception 'export_busy' using errcode = '40001';   -- three tries and still no job and no open one: ask the caller to retry
    end if;

    -- THE CAP IS CHECKED AGAIN AFTER THE INSERT (013, the worker half: the residual window the header of 7b describes is closed here). The count above ran
    -- BEFORE the insert, and the unique index only serialises two requests while the winner's job is still OPEN: if the worker finished that job between
    -- the winner's commit and this request waking, this insert succeeds past the cap. Counting again (it sees every committed row, the winner's included)
    -- and raising rolls this insert back, so the cap is never exceeded, whatever the worker does in between
    -- (db/tests/export_worker_013_check.sh, part W: two requests at a cap of 1 with the first job completed between them).
    if v_inserted then
      select count(*) into v_made from export_job j
      where j.tenant_id = p_tenant and j.created_at > now() - interval '24 hours' and (j.failure_code is null or j.failure_code = 'legacy' or (j.failure_code = 'abandoned' and j.attempts = 0));
      if v_made > least(greatest(coalesce(p_max_per_24h, 3), 1), 20) then
        select j.created_at into v_oldest from export_job j
        where j.tenant_id = p_tenant and j.created_at > now() - interval '24 hours' and (j.failure_code is null or j.failure_code = 'legacy' or (j.failure_code = 'abandoned' and j.attempts = 0))
        order by j.created_at
        offset greatest(v_made - 1 - least(greatest(coalesce(p_max_per_24h, 3), 1), 20), 0) limit 1;
        v_wait := greatest(1, ceil(extract(epoch from (v_oldest + interval '24 hours' - now()))))::bigint::text;
        raise exception 'export_rate_limited' using errcode = '22023', detail = v_wait, hint = v_wait;
      end if;
    end if;
  end if;

  if not v_inserted then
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
create or replace function export_download_open(p_tenant uuid, p_job uuid, p_max_opens integer default 5)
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
  -- FOR UPDATE: the row is locked for the rest of the transaction, so two parallel opens take the count one after the other.
  select j.id, j.scope, j.format, j.storage_key, j.row_count, j.completed_at, j.opens into v_job
  from export_job j
  where j.id = p_job and j.tenant_id = p_tenant and j.status = 'complete' and j.storage_key is not null
    and j.storage_key like 'exports/' || p_tenant::text || '/%'
    and j.completed_at <= now()
  for update;
  if not found then
    raise exception 'export_not_available' using errcode = '22023';
  end if;
  if v_job.completed_at < now() - interval '1 hour' then
    raise exception 'export_expired' using errcode = '22023';
  end if;
  if v_job.opens >= least(greatest(coalesce(p_max_opens, 5), 1), 50) then
    raise exception 'export_open_limit' using errcode = '22023';
  end if;

  update export_job j set opens = j.opens + 1 where j.id = v_job.id;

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
    'export_request(uuid, text, text, integer)'::regprocedure,
    'export_download_open(uuid, uuid, integer)'::regprocedure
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
