-- Control coverage for export_job: behavioural proof of its two RLS controls, which the mutation gate
-- found neuterable with every suite green:
--   policy export_job.staff_only (tenant_id = app_tenant() and app_actor_type() = 'staff', FOR ALL)
--   the table's row-level security (enabled and forced)
-- Demo flow 5 ("full export") is staff-triggered and writes this table, so it is no longer backlog.
--
-- Runs as portico_app with the session context set as the application sets it. Nothing reads
-- pg_policies. Every "sees nothing" has a positive sibling (same table, staff of the owning tenant,
-- non-zero), and refused writes are verified as the superuser afterwards: refused means unchanged.
-- Unconditioned UPDATE and DELETE statements are used for the negative write checks, so only the
-- policy is in the way (a WHERE clause is also gated by the SELECT side of the same policy).
--
-- Rule asserted: export_job is STAFF-ONLY within the tenant, and (migration 012) written only through definer functions.
-- A business or anonymous actor sees nothing and nobody crosses a tenant. READS are through a column list that leaves
-- storage_key, attempts and lease_until out ([C1]-[C5]). Every direct INSERT, UPDATE and DELETE by portico_app is refused with
-- SQLSTATE 42501 (permission denied for table), whoever the actor is ([W1]-[W12], [P2], [V1]-[V5]).
--
-- THE ROLE GATE IS THE DATABASE'S (W5-prerequisites items 1 and 5; before 012 it was the API's alone). export_request() and
-- export_download_open() accept only an ACTIVE staff_admin of the session's own tenant, and take the requester from the verified
-- session: [P1] a viewer is refused (insufficient_role), [P2] requested_by is never the caller's to name, [P3] an unknown or
-- foreign staff id is refused (not_authenticated), where today's tests used to document the opposite. [X], [D], [A], [G] cover
-- the functions: idempotency, the one-hour download window, one error for unknown / foreign / not-complete jobs, the audit rows
-- (who, scope, format, row count, never a storage key), and portico_auth being unable to execute either function.
-- The role matrix is UNVERIFIED against the proposal (escalation 3); see the header of migration 012.
--
-- Self-seeding under unique slugs ('ej-ctl-...'), pre-cleaned, removed at the end.
--
-- The hand-neuter driver that proves each assertion red lives next to this suite's evidence:
-- artifacts/w7/export-job/neuter-driver.sh.
\set ON_ERROR_STOP on

do $pre$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 'ej\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $pre$;

create function ej_assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create function ej_assert_text(actual text, expected_like text, label text)
returns void language plpgsql as $fn$
begin
  if actual is null or actual not like expected_like then
    raise exception 'FAIL % : expected like [%], got [%]', label, expected_like, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create function ej_ctx(p_tenant text, p_actor text, p_account text, p_staff text default '')
returns void language plpgsql as $fn$
begin
  perform set_config('app.staff_id',   coalesce(p_staff, ''), false);
  perform set_config('app.tenant_id',  coalesce(p_tenant, ''), false);
  perform set_config('app.actor_type', coalesce(p_actor, ''), false);
  perform set_config('app.account_id', coalesce(p_account, ''), false);
end $fn$;

-- Run a statement as the current session: 'rows=N' or 'err=<sqlstate>: <message>'.
create function ej_run(p_sql text)
returns text language plpgsql as $fn$
declare n bigint;
begin
  execute p_sql;
  get diagnostics n = row_count;
  return 'rows=' || n;
exception when others then
  return 'err=' || sqlstate || ': ' || sqlerrm;
end $fn$;

-- The HINT an exception carries (the same number: a .NET client cannot read DETAIL unless "Include Error Detail" is on).
create function ej_hint(p_sql text)
returns text language plpgsql as $fn$
declare h text;
begin
  execute p_sql;
  return 'no error';
exception when others then
  get stacked diagnostics h = pg_exception_hint;
  return coalesce(h, '');
end $fn$;

-- The DETAIL an exception carries (export_rate_limited puts the seconds until the oldest counted job leaves the window there).
create function ej_detail(p_sql text)
returns text language plpgsql as $fn$
declare d text;
begin
  execute p_sql;
  return 'no error';
exception when others then
  get stacked diagnostics d = pg_exception_detail;
  return coalesce(d, '');
end $fn$;

-- ---------------------------------------------------------------- fixture (superuser)
delete from tenant where slug like 'ej-ctl-%';

select 'ej-ctl-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'EJ A'), (:'slug' || '-b', 'EJ B'), (:'slug' || '-c', 'EJ C'), (:'slug' || '-d', 'EJ D'),
  (:'slug' || '-e', 'EJ E'), (:'slug' || '-f', 'EJ F'), (:'slug' || '-g', 'EJ G');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb,
       (select id::text from tenant where slug = :'slug' || '-c') as tc,
       (select id::text from tenant where slug = :'slug' || '-d') as td,
       (select id::text from tenant where slug = :'slug' || '-e') as te,
       (select id::text from tenant where slug = :'slug' || '-f') as tf,
       (select id::text from tenant where slug = :'slug' || '-g') as tg \gset
insert into staff_user (tenant_id, email, password_hash, display_name, role) values
  (:'ta'::uuid, 'sa@ej.test', 'HASH', 'SA', 'staff_admin'),
  (:'tb'::uuid, 'sb@ej.test', 'HASH', 'SB', 'staff_admin'),
  (:'tc'::uuid, 'sc@ej.test', 'HASH', 'SC', 'staff_admin'),
  (:'td'::uuid, 'sd@ej.test', 'HASH', 'SD', 'staff_admin'),
  (:'te'::uuid, 'se@ej.test', 'HASH', 'SE', 'staff_admin'),
  (:'tf'::uuid, 'sf@ej.test', 'HASH', 'SF', 'staff_admin'),
  (:'tg'::uuid, 'sg@ej.test', 'HASH', 'SG', 'staff_admin'),
  (:'ta'::uuid, 'viewer@ej.test', 'HASH', 'SV', 'staff_viewer'),
  (:'ta'::uuid, 'reviewer@ej.test', 'HASH', 'SR', 'staff_reviewer');
insert into staff_user (tenant_id, email, password_hash, display_name, role, status) values
  (:'ta'::uuid, 'suspended@ej.test', 'HASH', 'SS', 'staff_admin', 'suspended');
insert into business_account (tenant_id, email, status) values (:'ta'::uuid, 'acct@ej.test', 'active');
select (select id::text from staff_user where email = 'sa@ej.test') as sa,
       (select id::text from staff_user where email = 'sb@ej.test') as sb,
       (select id::text from staff_user where email = 'viewer@ej.test') as sv,
       (select id::text from staff_user where email = 'sc@ej.test') as sc,
       (select id::text from staff_user where email = 'sd@ej.test') as sd,
       (select id::text from staff_user where email = 'se@ej.test') as se,
       (select id::text from staff_user where email = 'sf@ej.test') as sf,
       (select id::text from staff_user where email = 'sg@ej.test') as sg,
       (select id::text from staff_user where email = 'reviewer@ej.test') as srev,
       (select id::text from staff_user where email = 'suspended@ej.test') as ssusp,
       (select id::text from business_account where email = 'acct@ej.test') as acct \gset

-- Two jobs in tenant A, one in tenant B. The filter column carries a marker the negative-write checks look for.
insert into export_job (tenant_id, requested_by, scope, format, filter, status, storage_key, completed_at) values
  (:'ta'::uuid, :'sa'::uuid, 'full', 'csv', '{"m":"orig"}', 'failed',   null, null),
  (:'ta'::uuid, :'sa'::uuid, 'full', 'csv', '{"m":"orig"}', 'complete', 'exports/' || :'ta' || '/orig.csv', now() - interval '3 days'),
  (:'tb'::uuid, :'sb'::uuid, 'full', 'csv', '{"m":"orig"}', 'failed',   null, null);
select set_config('ej.ta', :'ta', false), set_config('ej.tb', :'tb', false),
       set_config('ej.sa', :'sa', false), set_config('ej.sb', :'sb', false);

-- Fixture sanity as the superuser, so a "sees 0" below cannot be an empty fixture.
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 2, '[F1] fixture: two tenant A jobs');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid), 1, '[F2] fixture: one tenant B job');

-- ================================================================ READS (portico_app)
set role portico_app;

select ej_ctx(:'ta', 'staff', '');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 2, '[R1] staff of tenant A sees both tenant A jobs');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid), 0, '[R2] staff of tenant A sees no tenant B job');
select ej_assert_eq((select count(*) from export_job), 2, '[R3] an unfiltered read by tenant A staff returns exactly tenant A''s jobs');
select ej_ctx(:'tb', 'staff', '');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 0, '[R4] staff of tenant B sees no tenant A job');
select ej_assert_eq((select count(*) from export_job), 1, '[R5] staff of tenant B sees exactly its own job');
select ej_ctx(:'ta', 'business', :'acct');
select ej_assert_eq((select count(*) from export_job), 0, '[R6] a business actor sees no export job');
select ej_ctx(:'ta', 'business', '');
select ej_assert_eq((select count(*) from export_job), 0, '[R7] a business actor with no account sees no export job');
select ej_ctx(:'tb', 'business', :'acct');
select ej_assert_eq((select count(*) from export_job), 0, '[R8] a business actor in tenant B holding a tenant A account id sees none');
select ej_ctx(:'ta', 'none', '');
select ej_assert_eq((select count(*) from export_job), 0, '[R9] an anonymous (none) actor sees no export job');
select ej_ctx('', 'staff', '');
select ej_assert_eq((select count(*) from export_job), 0, '[R10] staff with no tenant in the session sees no export job');
-- The actor type is compared exactly: unset or empty means 'none', and a near miss is not 'staff'.
select ej_ctx(:'ta', '', '');
select ej_assert_eq((select count(*) from export_job), 0, '[R11] an empty actor type sees no export job');
select ej_ctx(:'ta', 'STAFF', '');
select ej_assert_eq((select count(*) from export_job), 0, '[R12] the actor type ''STAFF'' (wrong case) sees no export job');
select ej_ctx(:'ta', 'admin', '');
select ej_assert_eq((select count(*) from export_job), 0, '[R13] an unknown actor type (''admin'') sees no export job');

-- ================================================================ DIRECT WRITES (portico_app): ALL REFUSED (012)
-- Migration 012 revokes INSERT, UPDATE and DELETE on export_job from portico_app: a job is created only by
-- export_request() and changed only by the worker's definer functions. So every direct write below is refused
-- with 42501 (permission denied for table), whoever the actor is, and refused means unchanged ([V1]-[V5]).
select ej_ctx(:'ta', 'staff', '', :'sa');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'csv')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W1] a staff admin of tenant A can no longer INSERT a job directly (42501); export_request() is the way in');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'csv')$q$, :'tb', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W2] a direct INSERT for tenant B by tenant A staff is refused (42501)');
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'csv')$q$, :'ta', :'sb')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W3] a direct INSERT for tenant A by tenant B staff is refused (42501)');
select ej_ctx(:'ta', 'business', :'acct');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'csv')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W4] a business actor''s direct INSERT is refused (42501)');
select ej_ctx(:'ta', 'none', '');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'csv')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W5] an anonymous actor''s direct INSERT is refused (42501)');

-- [P1]-[P3] REWRITTEN (W5-prerequisites items 1, 5). They used to document three things the database allowed: a viewer could
-- queue an export, a tenant-B user could be named as requested_by, and a random uuid hit the plain foreign key. Now the role is
-- the database's gate and requested_by is never the caller's to name. export_request() is the only way in.
select ej_ctx(:'ta', 'staff', '', :'sv');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: insufficient_role', '[P1] a staff_viewer session is refused by export_request (42501 insufficient_role); it used to queue an export');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'csv')$q$, :'ta', :'sb')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[P2] a tenant A caller cannot name a tenant B staff user as requested_by: the column is not theirs to write at all (42501)');
-- [P3] was "a random uuid is refused by the plain foreign key (23503)", which only held while the table took direct inserts, and is
-- what made [P2] mean something. It is re-pointed at export_request: a requester that is not a real, active member of this tenant
-- is refused, whatever the foreign key would have said.
select ej_ctx(:'ta', 'staff', '', gen_random_uuid()::text);
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[P3] an unknown staff id in the session is refused (42501 not_authenticated), not a foreign key error');
select ej_ctx(:'ta', 'staff', '', :'sb');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[P3b] a tenant B staff id in a tenant A session is refused the same way (P2''s meaning rests on this)');
select ej_ctx(:'ta', 'staff', '', '');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[P3c] a staff session with no staff id is refused the same way');

-- UPDATE and DELETE: unconditioned, as before, but now no actor can change or remove a job directly.
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run($q$update export_job set filter = '{"m":"marked"}'$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W6] staff of tenant B''s unconditioned UPDATE is refused (42501); it used to land on its own job');
select ej_ctx(:'ta', 'business', :'acct');
select ej_run($q$update export_job set filter = '{"m":"marked"}'$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W7] a business actor''s unconditioned UPDATE is refused (42501)');
select ej_ctx(:'ta', 'none', '');
select ej_run($q$update export_job set filter = '{"m":"marked"}'$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W8] an anonymous actor''s unconditioned UPDATE is refused (42501)');
select ej_ctx(:'ta', 'staff', '', :'sa');
select ej_run(format($q$update export_job set tenant_id = %L::uuid$q$, :'tb')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W9] staff of tenant A cannot re-home its jobs: no UPDATE at all (42501)');
select ej_run($q$update export_job set status = 'complete', storage_key = 'exports/x', row_count = 1$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W9b] staff cannot mark a job complete or set its storage key or row count (W5-prerequisites item 2)');
select ej_ctx(:'tb', 'business', :'acct');
select ej_run($q$delete from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W10] a business actor''s unconditioned DELETE is refused (42501)');
select ej_ctx(:'ta', 'none', '');
select ej_run($q$delete from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W11] an anonymous actor''s unconditioned DELETE is refused (42501)');

-- Superuser's view: refused means unchanged.
reset role;
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid and filter = '{"m":"orig"}'), 2,
                    '[V1] tenant A''s two original jobs are unchanged (no marker, not moved)');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid and filter = '{"m":"orig"}'), 1,
                    '[V2] tenant B''s job is unchanged too: no actor''s UPDATE landed (the old positive control went with the privilege)');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 2,
                    '[V3] tenant A has exactly its two original jobs: no refused INSERT and no refused request added one');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid), 1,
                    '[V4] tenant B still has exactly its one job');
select ej_assert_eq((select count(*) from export_job where storage_key is not null), 1,
                    '[V4b] no job was given a storage key: the fixture''s one complete job still holds the only one');

set role portico_app;
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run($q$delete from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[W12] staff of tenant B''s unconditioned DELETE is refused (42501): staff can no longer delete their own jobs (W5-prerequisites item 2)');
reset role;
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 2, '[V5] tenant A''s jobs all survived');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid), 1, '[V5b] tenant B''s job survived its own staff''s DELETE');

-- ================================================================ COLUMN-LEVEL SELECT (storage_key never reaches the request path)
set role portico_app;
select ej_ctx(:'ta', 'staff', '', :'sa');
select ej_run($q$select storage_key from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[C1] portico_app cannot SELECT storage_key (W5-prerequisites item 4)');
select ej_run($q$select * from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[C2] SELECT * is refused too: it includes storage_key');
select ej_run($q$select attempts from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[C3] the worker''s attempt counter is not readable on the request path');
select ej_run($q$select lease_until from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[C4] nor is the lease');
select ej_run($q$select opens from export_job$q$) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for table export_job', '[C6] nor is the count of times it was opened');
select ej_run($q$select id, tenant_id, requested_by, scope, format, filter, status, row_count, created_at, completed_at, failure_code from export_job$q$) as r \gset
select ej_assert_text(:'r', 'rows=2', '[C5] the status columns staff need are readable, and tenant A staff see their two jobs (positive control)');

-- ================================================================ export_request (012)
select ej_ctx(:'ta', 'staff', '', :'sa');
select job_id::text as job_id, status, already_open::text as already_open from export_request(:'ta'::uuid, 'full', 'csv') \gset x1_
select ej_assert_text(:'x1_status', 'queued', '[X1] an admin''s request returns a queued job');
select ej_assert_text(:'x1_already_open', 'false', '[X1b] and says it is new');
select job_id::text as job_id, status, already_open::text as already_open from export_request(:'ta'::uuid, 'full', 'csv') \gset x2_
select ej_assert_text(:'x2_job_id', :'x1_job_id', '[X2] asking again while one is open returns the SAME job (no duplicate export)');
select ej_assert_text(:'x2_already_open', 'true', '[X2b] and says so');

select ej_ctx(:'ta', 'staff', '', :'sv');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: insufficient_role', '[X3] a viewer is refused even while a job is open (no read of the open job through the request)');
select ej_ctx(:'ta', 'staff', '', :'srev');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: insufficient_role', '[X4] a staff_reviewer is refused: a full export is admin only');
select ej_ctx(:'ta', 'staff', '', :'ssusp');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[X5] a suspended admin is refused');
select ej_ctx(:'ta', 'business', :'acct', :'sa');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[X6] a business actor is refused even holding a staff id setting');
select ej_ctx(:'ta', 'none', '', :'sa');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[X7] an anonymous actor is refused');
select ej_ctx(:'ta', 'staff', '', :'sa');
select ej_run(format($q$select * from export_request(%L::uuid, 'documents', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_unsupported', '[X8] only a full export is available: another scope is refused (22023)');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'zip')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_unsupported', '[X8b] only CSV is available: another format is refused (22023)');
select ej_run(format($q$select * from export_request(%L::uuid, null, null)$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_unsupported', '[X8c] a missing scope or format is refused the same way');
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: tenant_mismatch', '[X9] tenant B''s session cannot request an export for tenant A (42501 tenant_mismatch)');
select job_id::text as job_id, already_open::text as already_open from export_request(:'tb'::uuid, 'full', 'csv') \gset x10_
select ej_assert_text(:'x10_already_open', 'false', '[X10] tenant B''s admin gets its own, separate job (an open job in A does not answer B)');

reset role;
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid and scope = 'full' and format = 'csv' and status in ('queued', 'running')), 1, '[V6] exactly one OPEN full/csv job exists for tenant A after two requests and every refusal');
select ej_assert_text((select requested_by::text || ' ' || status from export_job where id = :'x1_job_id'::uuid), :'sa' || ' queued',
                      '[V7] requested_by is the SESSION''s staff user (the caller named nobody), and the job is queued');
select ej_assert_text((select requested_by::text from export_job where id = :'x10_job_id'::uuid), :'sb', '[V7b] tenant B''s job names tenant B''s admin');
select ej_assert_eq((select count(*) from audit_event where entity_type = 'export_job' and entity_id = :'x1_job_id'::uuid and action = 'export.requested'), 1,
                    '[A1] one export.requested audit row for the job, though it was asked for twice');
select ej_assert_text((select actor_type || ' ' || actor_id::text || ' ' || (after->>'scope') || ' ' || (after->>'format') from audit_event
                        where entity_id = :'x1_job_id'::uuid and action = 'export.requested'),
                      'staff ' || :'sa' || ' full csv', '[A2] the audit row names who (actor staff, the admin), and what (scope, format)');
select ej_assert_eq((select count(*) from audit_event where action = 'export.requested' and tenant_id = :'ta'::uuid), 1,
                    '[A3] no audit row for a refused request');
select ej_assert_text((select actor_type || ' ' || actor_id::text || ' ' || (after->>'job_requested_by') from audit_event
                        where entity_id = :'x1_job_id'::uuid and action = 'export.request_reused'),
                      'staff ' || :'sa' || ' ' || :'sa', '[A7] asking again while a job is open is audited too (export.request_reused): who asked, and who the open job belongs to');
select ej_assert_eq((select count(*) from audit_event where action = 'export.request_reused' and tenant_id = :'ta'::uuid), 1,
                    '[A8] exactly one reuse row: the one repeated request');

-- A role that is not portico_app cannot call it at all (990's pin).
set role portico_auth;
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for function export_request', '[G1] portico_auth cannot execute export_request');
reset role;

-- ================================================================ export_download_open (012)
select gen_random_uuid()::text as dl_ok, gen_random_uuid()::text as dl_55, gen_random_uuid()::text as dl_65,
       gen_random_uuid()::text as dl_b,
       gen_random_uuid()::text as dl_future, gen_random_uuid()::text as dl_other_prefix \gset
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at) values
  (:'dl_ok'::uuid, :'ta'::uuid, :'sa'::uuid, 'full', 'csv', 'complete', 'exports/' || :'ta' || '/' || :'dl_ok' || '.csv', 7, now() - interval '5 minutes'),
  (:'dl_55'::uuid, :'ta'::uuid, :'sa'::uuid, 'full', 'csv', 'complete', 'exports/' || :'ta' || '/' || :'dl_55' || '.csv', 3, now() - interval '55 minutes'),
  (:'dl_65'::uuid, :'ta'::uuid, :'sa'::uuid, 'full', 'csv', 'complete', 'exports/' || :'ta' || '/' || :'dl_65' || '.csv', 3, now() - interval '65 minutes'),
  (:'dl_b'::uuid,  :'tb'::uuid, :'sb'::uuid, 'full', 'csv', 'complete', 'exports/' || :'tb' || '/' || :'dl_b'  || '.csv', 9, now() - interval '5 minutes');
-- Rows no honest path writes but a planted or legacy row could be: a completion time in the future, and a key under ANOTHER tenant's prefix.
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at) values
  (:'dl_future'::uuid,       :'ta'::uuid, :'sa'::uuid, 'full', 'csv', 'complete', 'exports/' || :'ta' || '/' || :'dl_future' || '.csv', 3, now() + interval '10 years'),
  (:'dl_other_prefix'::uuid, :'ta'::uuid, :'sa'::uuid, 'full', 'csv', 'complete', 'exports/' || :'tb' || '/' || :'dl_other_prefix' || '.csv', 3, now() - interval '5 minutes');

set role portico_app;
select ej_ctx(:'ta', 'staff', '', :'sa');
select storage_key as storage_key, row_count::text as row_count from export_download_open(:'ta'::uuid, :'dl_ok'::uuid) \gset d1_
select ej_assert_text(:'d1_storage_key', 'exports/' || :'ta' || '/' || :'dl_ok' || '.csv', '[D1] an admin gets the storage key of a complete job (server-side only: it is never in an API response)');
select ej_assert_text(:'d1_row_count', '7', '[D1b] and the row count');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_55')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[D2] a job completed 55 minutes ago is still inside the one-hour window');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_65')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_expired', '[D3] a job completed 65 minutes ago has expired (22023 export_expired)');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'x1_job_id')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_not_available', '[D4] a queued job (the one [X1] opened) cannot be downloaded (22023 export_not_available)');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_future')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_not_available', '[D4b] a job whose completed_at is in the FUTURE is not available (a planted row would otherwise download for ever)');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_other_prefix')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_not_available', '[D4c] a key under another tenant''s prefix is not available');
select ej_run(format($q$select * from export_download_open(%L::uuid, gen_random_uuid())$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_not_available', '[D5] an unknown job id says exactly the same');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_b')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_not_available', '[D6] tenant B''s complete job, asked for from tenant A, says exactly the same (no existence leak)');
select ej_ctx(:'ta', 'staff', '', :'sv');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=42501: insufficient_role', '[D7] a viewer cannot download');
select ej_ctx(:'ta', 'staff', '', :'srev');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=42501: insufficient_role', '[D8] a reviewer cannot download');
select ej_ctx(:'ta', 'staff', '', :'ssusp');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[D9] a suspended admin cannot download');
select ej_ctx(:'ta', 'business', :'acct', :'sa');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=42501: not_authenticated', '[D10] a business actor cannot download');
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=42501: tenant_mismatch', '[D11] tenant B''s session cannot reach into tenant A (tenant_mismatch)');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'tb', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_not_available', '[D12] tenant B''s own session asking for tenant A''s job id finds nothing');
set role portico_auth;
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid)$q$, :'ta', :'dl_ok')) as r \gset
select ej_assert_text(:'r', 'err=42501: permission denied for function export_download_open', '[G2] portico_auth cannot execute export_download_open');
reset role;

select ej_assert_eq((select count(*) from audit_event where action = 'export.downloaded' and tenant_id = :'ta'::uuid), 2,
                    '[A4] exactly two export.downloaded rows: the two successful opens ([D1], [D2]); no row for any refusal');
select ej_assert_text((select actor_type || ' ' || actor_id::text || ' ' || (after->>'row_count') || ' ' || (after->>'scope') from audit_event
                        where entity_id = :'dl_ok'::uuid and action = 'export.downloaded'),
                      'staff ' || :'sa' || ' 7 full', '[A5] the download row names who, the scope and the row count');
select ej_assert_eq((select count(*) from audit_event where action like 'export.%' and tenant_id in (:'ta'::uuid, :'tb'::uuid)
                       and (coalesce(after::text, '') like '%exports/%' or coalesce(before::text, '') like '%exports/%')), 0,
                    '[A6] no audit row, of any export action, contains a storage key');

-- ================================================================ CONSTRAINTS AND THE ONE-OPEN-EXPORT INDEX (the second writer: the owner)
-- Anything that writes as the owner (a migration, a worker function, a future endpoint) is held to the same shape.
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'documents', 'csv')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=23514: %export_job_scope_format_check%', '[K1] the OWNER cannot insert a scope other than full: the table says so, not only the function');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=23514: %export_job_scope_format_check%', '[K2] nor a format other than csv');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format, status) values (%L::uuid, %L::uuid, 'full', 'csv', 'complete')$q$, :'tb', :'sb')) as r \gset
select ej_assert_text(:'r', 'err=23514: %export_job_complete_has_key_check%', '[K3] a complete job without a storage key and a completion time is refused');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format, status, storage_key) values (%L::uuid, %L::uuid, 'full', 'csv', 'complete', 'exports/x')$q$, :'tb', :'sb')) as r \gset
select ej_assert_text(:'r', 'err=23514: %export_job_complete_has_key_check%', '[K3b] a key alone is not enough: it needs the completion time too');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format, status) values (%L::uuid, %L::uuid, 'full', 'csv', 'queued')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=23505: %export_job_one_open_full_csv%', '[K4] a second OPEN full export for a tenant is refused by the schema (unique index), whoever writes it');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format, status) values (%L::uuid, %L::uuid, 'full', 'csv', 'failed')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[K5] a terminal job does not count as open: any number of failed jobs may exist (positive control)');

-- ================================================================ ABANDONED JOBS never block the tenant (tenant C)
set role portico_app;
select ej_ctx(:'tc', 'staff', '', :'sc');
reset role;
-- (a) a job queued 20 minutes ago and never claimed is abandoned: a new request replaces it
insert into export_job (id, tenant_id, requested_by, scope, format, status, created_at) values
  (gen_random_uuid(), :'tc'::uuid, :'sc'::uuid, 'full', 'csv', 'queued', now() - interval '20 minutes');
select id::text as old_queued from export_job where tenant_id = :'tc'::uuid and status = 'queued' \gset
set role portico_app;
select ej_ctx(:'tc', 'staff', '', :'sc');
select job_id::text as job_id, already_open::text as already_open from export_request(:'tc'::uuid, 'full', 'csv') \gset ab1_
select ej_assert_text(:'ab1_already_open', 'false', '[X11] a job queued 20 minutes ago is abandoned: a new request makes a NEW job');
reset role;
select ej_assert_eq((select count(*) from export_job where id = :'old_queued'::uuid and status = 'failed' and failure_code = 'abandoned'), 1, '[X11b] and the old job is marked failed / abandoned');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tc'::uuid and status in ('queued', 'running')), 1, '[X11c] still exactly one open job');
-- (b) a FRESH queued job (just made, [X11]'s) still dedupes
set role portico_app;
select ej_ctx(:'tc', 'staff', '', :'sc');
select job_id::text as job_id, already_open::text as already_open from export_request(:'tc'::uuid, 'full', 'csv') \gset ab2_
select ej_assert_text(:'ab2_job_id', :'ab1_job_id', '[X12] a fresh queued job still dedupes: the same job comes back');
select ej_assert_text(:'ab2_already_open', 'true', '[X12b] and says so');
reset role;
-- (c) a running job whose lease is still in the future dedupes; (d) one whose lease has expired is abandoned
update export_job set status = 'running', lease_until = now() + interval '5 minutes', created_at = now() - interval '2 hours' where id = :'ab1_job_id'::uuid;
set role portico_app;
select ej_ctx(:'tc', 'staff', '', :'sc');
select job_id::text as job_id, already_open::text as already_open from export_request(:'tc'::uuid, 'full', 'csv') \gset ab3_
select ej_assert_text(:'ab3_job_id', :'ab1_job_id', '[X13] a RUNNING job with a live lease dedupes, however old it is');
reset role;
update export_job set lease_until = now() - interval '1 minute' where id = :'ab1_job_id'::uuid;
set role portico_app;
select ej_ctx(:'tc', 'staff', '', :'sc');
select job_id::text as job_id, already_open::text as already_open from export_request(:'tc'::uuid, 'full', 'csv') \gset ab4_
select ej_assert_text(:'ab4_already_open', 'false', '[X14] a RUNNING job whose lease expired is abandoned: a new request makes a NEW job');
reset role;
select ej_assert_eq((select count(*) from export_job where id = :'ab1_job_id'::uuid and status = 'failed' and failure_code = 'abandoned'), 1, '[X14b] and the expired one is marked failed / abandoned');

-- ================================================================ THE REQUEST CAP IS THE DATABASE'S, atomic with the insert (tenant D)
-- p_max_per_24h counts export_job rows created in the last 24 hours, after the abandon rule and in the insert's own transaction.
set role portico_app;
select ej_ctx(:'td', 'staff', '', :'sd');
select job_id::text as job_id from export_request(:'td'::uuid, 'full', 'csv', 2) \gset cp1_
reset role;
update export_job set status = 'failed' where id = :'cp1_job_id'::uuid;
set role portico_app;
select ej_ctx(:'td', 'staff', '', :'sd');
select job_id::text as job_id, already_open::text as already_open from export_request(:'td'::uuid, 'full', 'csv', 2) \gset cp2_
select ej_assert_text(:'cp2_already_open', 'false', '[X15] the second new export inside a cap of 2 is made');
reset role;
update export_job set status = 'failed' where id = :'cp2_job_id'::uuid;
set role portico_app;
select ej_ctx(:'td', 'staff', '', :'sd');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv', 2)$q$, :'td')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_rate_limited', '[X16] the third new export inside the cap of 2 is refused by the database (22023 export_rate_limited)');
select ej_detail(format($q$select * from export_request(%L::uuid, 'full', 'csv', 2)$q$, :'td')) as d \gset
select ej_assert_eq((:'d' ~ '^[0-9]+$' and :'d'::bigint between 1 and 86400)::int, 1, '[X16b] and says in DETAIL how many seconds until the oldest counted job leaves the window (a positive number of at most 24 h)');
select ej_assert_eq(case when :'d'::bigint > 86000 then 1 else 0 end, 1, '[X16c] about 24 h: the oldest job was made a moment ago');
reset role;
-- a refusal changes nothing: still two rows, no third
select ej_assert_eq((select count(*) from export_job where tenant_id = :'td'::uuid), 2, '[X16d] the refusal created nothing');
-- a repeat of an OPEN job is not a new export, so the cap does not refuse it
update export_job set status = 'queued' where id = :'cp2_job_id'::uuid;
set role portico_app;
select ej_ctx(:'td', 'staff', '', :'sd');
select job_id::text as job_id, already_open::text as already_open from export_request(:'td'::uuid, 'full', 'csv', 2) \gset cp3_
select ej_assert_text(:'cp3_job_id', :'cp2_job_id', '[X17] the cap is reached but a fresh open job still dedupes: the same job comes back');
reset role;
-- a STALE queued job is abandoned, and replacing it would be a THIRD new export: the cap refuses it
update export_job set created_at = now() - interval '20 minutes' where id = :'cp2_job_id'::uuid;
set role portico_app;
select ej_ctx(:'td', 'staff', '', :'sd');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv', 2)$q$, :'td')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_rate_limited', '[X18] a stale queued job when the cap is already reached gives export_rate_limited, not a new job');
reset role;
select ej_assert_eq((select count(*) from export_job where id = :'cp2_job_id'::uuid and status = 'queued'), 1, '[X18b] the refusal rolled the abandon update back with it');

-- ================================================================ THE OPEN CAP IS THE DATABASE'S, atomic with the open (the job row is locked)
select gen_random_uuid()::text as op_job \gset
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at) values
  (:'op_job'::uuid, :'tb'::uuid, :'sb'::uuid, 'full', 'csv', 'complete', 'exports/' || :'tb' || '/' || :'op_job' || '.csv', 3, now() - interval '5 minutes');
set role portico_app;
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid, 2)$q$, :'tb', :'op_job')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[D13] the first open inside a cap of 2 succeeds');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid, 2)$q$, :'tb', :'op_job')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[D13b] and the second');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid, 2)$q$, :'tb', :'op_job')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_open_limit', '[D13c] the third is refused by the database (22023 export_open_limit)');
reset role;
select ej_assert_eq((select opens::bigint from export_job where id = :'op_job'::uuid), 2, '[D14] the job records exactly the two opens that happened (a refusal opens nothing)');
select ej_assert_eq((select count(*) from audit_event where action = 'export.downloaded' and entity_id = :'op_job'::uuid), 2, '[D14b] and exactly two audit rows');

-- ================================================================ THE CEILINGS ARE THE DATABASE'S TOO (round 3)
-- The API clamps what it sends, but the function does not trust its caller: least(p_max_per_24h, 20) and least(p_max_opens, 50).
-- Tenant E: 19 jobs in the last day, all failed. A cap of a million still allows the 20th new export and refuses the 21st.
insert into export_job (tenant_id, requested_by, scope, format, status, created_at)
  select :'te'::uuid, :'se'::uuid, 'full', 'csv', 'failed', now() - make_interval(mins => g) from generate_series(1, 19) g;
set role portico_app;
select ej_ctx(:'te', 'staff', '', :'se');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv', 1000000)$q$, :'te')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[X19] a cap of a million still allows the 20th new export in a day (the ceiling is 20, not the caller''s number)');
reset role;
update export_job set status = 'failed' where tenant_id = :'te'::uuid and status = 'queued';
set role portico_app;
select ej_ctx(:'te', 'staff', '', :'se');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv', 1000000)$q$, :'te')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_rate_limited', '[X19b] and refuses the 21st whatever cap the caller names: the database''s own ceiling');
reset role;

-- Tenant F: 25 jobs, all made 25 hours ago. They are outside the 24 h window, so none of them counts: a cap of 1 still allows a new export.
insert into export_job (tenant_id, requested_by, scope, format, status, created_at)
  select :'tf'::uuid, :'sf'::uuid, 'full', 'csv', 'failed', now() - interval '25 hours' - make_interval(mins => g) from generate_series(1, 25) g;
set role portico_app;
select ej_ctx(:'tf', 'staff', '', :'sf');
select ej_run(format($q$select * from export_request(%L::uuid, 'full', 'csv', 1)$q$, :'tf')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[X21] jobs made more than 24 hours ago do not count against the cap (25 of them, cap 1, a new export is made)');
reset role;

-- Tenant G: three jobs made 20 h, 10 h and 1 h ago, cap 2. Made 3, so TWO must leave the window before a new export is allowed: Retry-After is the
-- time until the (made - cap + 1)th oldest job (the 10 h one: 14 h = 50400 s) leaves it, not the oldest (20 h: 4 h = 14400 s).
insert into export_job (tenant_id, requested_by, scope, format, status, created_at) values
  (:'tg'::uuid, :'sg'::uuid, 'full', 'csv', 'failed', now() - interval '20 hours'),
  (:'tg'::uuid, :'sg'::uuid, 'full', 'csv', 'failed', now() - interval '10 hours'),
  (:'tg'::uuid, :'sg'::uuid, 'full', 'csv', 'failed', now() - interval '1 hour');
set role portico_app;
select ej_ctx(:'tg', 'staff', '', :'sg');
select ej_detail(format($q$select * from export_request(%L::uuid, 'full', 'csv', 2)$q$, :'tg')) as d \gset
select ej_assert_eq((:'d' ~ '^[0-9]+$' and :'d'::bigint between 50300 and 50400)::int, 1, '[X20] the wait is until the (made - cap + 1)th oldest job leaves the window (about 14 h), not the oldest''s (4 h)');
select ej_hint(format($q$select * from export_request(%L::uuid, 'full', 'csv', 2)$q$, :'tg')) as h \gset
-- (a literal cast such as ''::bigint is evaluated when the statement is PARSED, so the numbers go through a values list: the cast then runs at
-- execution, behind the CASE, and an empty HINT fails this assertion by name instead of erroring out of it)
select ej_assert_eq((select case when v.h ~ '^[0-9]+$' then abs(v.h::bigint - v.d::bigint) <= 2 else false end from (values (:'h', :'d')) v(h, d))::int, 1, '[X20b] the same number is in HINT, which is what the API (Npgsql hides DETAIL) reads for Retry-After');
reset role;

-- The open ceiling: a job already opened 49 times allows one more with a cap of a million, then the 50th-open ceiling refuses.
select gen_random_uuid()::text as oc_job \gset
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at, opens) values
  (:'oc_job'::uuid, :'tb'::uuid, :'sb'::uuid, 'full', 'csv', 'complete', 'exports/' || :'tb' || '/' || :'oc_job' || '.csv', 3, now() - interval '5 minutes', 49);
set role portico_app;
select ej_ctx(:'tb', 'staff', '', :'sb');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid, 1000000)$q$, :'tb', :'oc_job')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[D15] a cap of a million still allows the 50th open');
select ej_run(format($q$select * from export_download_open(%L::uuid, %L::uuid, 1000000)$q$, :'tb', :'oc_job')) as r \gset
select ej_assert_text(:'r', 'err=22023: export_open_limit', '[D15b] and refuses the 51st whatever cap the caller names: the database''s own ceiling is 50');
reset role;

-- ---------------------------------------------------------------- cleanup (superuser)
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b', :'slug' || '-c', :'slug' || '-d', :'slug' || '-e', :'slug' || '-f', :'slug' || '-g');
drop function ej_hint(text);
drop function ej_detail(text);
drop function ej_run(text);
drop function ej_ctx(text, text, text, text);
drop function ej_assert_text(text, text, text);
drop function ej_assert_eq(bigint, bigint, text);
