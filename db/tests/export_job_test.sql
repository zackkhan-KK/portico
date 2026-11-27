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
-- Rule asserted: export_job is STAFF-ONLY within the tenant. A business or anonymous actor sees,
-- inserts, updates and deletes nothing, and nobody crosses a tenant. Refused inserts fail with
-- SQLSTATE 42501 and the row-level-security message.
--
-- WHAT THE DATABASE DOES NOT GATE. The staff gate is app_actor_type() = 'staff'. It is not the staff
-- ROLE: a staff_viewer passes it exactly like a staff_admin, because the session carries an actor type
-- and a tenant and nothing else. Which role may request an export is enforced by the API and belongs
-- to W5's API tests; [P1] documents today's database behaviour so a change to it is deliberate.
-- Likewise requested_by is a plain foreign key: [P2] documents that a cross-tenant requested_by is
-- accepted TODAY. Both are named for the W5 migration that flips them (docs/reviews/W5-prerequisites.md);
-- when it lands these two assertions are expected to change, and that is the intended signal.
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

create function ej_ctx(p_tenant text, p_actor text, p_account text)
returns void language plpgsql as $fn$
begin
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

-- ---------------------------------------------------------------- fixture (superuser)
delete from tenant where slug like 'ej-ctl-%';

select 'ej-ctl-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'EJ A'), (:'slug' || '-b', 'EJ B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset
insert into staff_user (tenant_id, email, password_hash, display_name, role) values
  (:'ta'::uuid, 'sa@ej.test', 'HASH', 'SA', 'staff_admin'),
  (:'tb'::uuid, 'sb@ej.test', 'HASH', 'SB', 'staff_admin'),
  (:'ta'::uuid, 'viewer@ej.test', 'HASH', 'SV', 'staff_viewer');
insert into business_account (tenant_id, email, status) values (:'ta'::uuid, 'acct@ej.test', 'active');
select (select id::text from staff_user where email = 'sa@ej.test') as sa,
       (select id::text from staff_user where email = 'sb@ej.test') as sb,
       (select id::text from staff_user where email = 'viewer@ej.test') as sv,
       (select id::text from business_account where email = 'acct@ej.test') as acct \gset

-- Two jobs in tenant A, one in tenant B. The filter column carries a marker the negative-write checks look for.
insert into export_job (tenant_id, requested_by, scope, format, filter, status) values
  (:'ta'::uuid, :'sa'::uuid, 'full',        'zip',  '{"m":"orig"}', 'queued'),
  (:'ta'::uuid, :'sa'::uuid, 'submissions', 'csv',  '{"m":"orig"}', 'complete'),
  (:'tb'::uuid, :'sb'::uuid, 'businesses',  'json', '{"m":"orig"}', 'queued');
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

-- ================================================================ WRITES (portico_app)
-- INSERT: the staff-triggered export, and every way it must be refused.
select ej_ctx(:'ta', 'staff', '');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[W1] staff of tenant A can queue an export in its own tenant');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'tb', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: %row-level security%', '[W2] staff of tenant A cannot queue an export for tenant B (42501, row-level security)');
select ej_ctx(:'tb', 'staff', '');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sb')) as r \gset
select ej_assert_text(:'r', 'err=42501: %row-level security%', '[W3] staff of tenant B cannot queue an export for tenant A (42501, row-level security)');
select ej_ctx(:'ta', 'business', :'acct');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: %row-level security%', '[W4] a business actor cannot queue an export (42501, row-level security)');
select ej_ctx(:'ta', 'none', '');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sa')) as r \gset
select ej_assert_text(:'r', 'err=42501: %row-level security%', '[W5] an anonymous actor cannot queue an export (42501, row-level security)');

-- DOCUMENTED CURRENT BEHAVIOUR (not endorsements; the W5 migration is expected to change both).
select ej_ctx(:'ta', 'staff', '');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sv')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[P1] TODAY: a staff session whose user is a staff_viewer can queue an export (role gating is the API''s, W5 API tests)');
select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, %L::uuid, 'full', 'zip')$q$, :'ta', :'sb')) as r \gset
select ej_assert_text(:'r', 'rows=1', '[P2] TODAY: a tenant A export may name a tenant B staff user as requested_by (plain FK); the W5 migration flips this');

select ej_run(format($q$insert into export_job (tenant_id, requested_by, scope, format) values (%L::uuid, gen_random_uuid(), 'full', 'zip')$q$, :'ta')) as r \gset
select ej_assert_text(:'r', 'err=23503: %', '[P3] TODAY: requested_by is a plain foreign key: a random uuid is refused with 23503 (this is what [P2] being green rests on)');

-- UPDATE: unconditioned, so only the policy stands in the way. The marker is set on the filter column.
select ej_ctx(:'tb', 'staff', '');
select ej_run($q$update export_job set filter = '{"m":"marked"}'$q$) as r \gset
select ej_assert_text(:'r', 'rows=1', '[W6] staff of tenant B''s unconditioned UPDATE lands on exactly its own job (positive control)');
select ej_ctx(:'ta', 'business', :'acct');
select ej_run($q$update export_job set filter = '{"m":"marked"}'$q$) as r \gset
select ej_assert_text(:'r', 'rows=0', '[W7] a business actor''s unconditioned UPDATE changes no job');
select ej_ctx(:'ta', 'none', '');
select ej_run($q$update export_job set filter = '{"m":"marked"}'$q$) as r \gset
select ej_assert_text(:'r', 'rows=0', '[W8] an anonymous actor''s unconditioned UPDATE changes no job');
select ej_ctx(:'ta', 'staff', '');
select ej_run(format($q$update export_job set tenant_id = %L::uuid$q$, :'tb')) as r \gset
select ej_assert_text(:'r', 'err=42501: %row-level security%', '[W9] staff of tenant A cannot re-home its jobs to tenant B (42501, row-level security)');

-- DELETE: unconditioned. 002 grants DELETE on this table, so the policy is what refuses (rows=0).
select ej_ctx(:'tb', 'business', :'acct');
select ej_run($q$delete from export_job$q$) as r \gset
select ej_assert_text(:'r', 'rows=0', '[W10] a business actor''s unconditioned DELETE removes no job');
select ej_ctx(:'ta', 'none', '');
select ej_run($q$delete from export_job$q$) as r \gset
select ej_assert_text(:'r', 'rows=0', '[W11] an anonymous actor''s unconditioned DELETE removes no job');

-- Superuser's view: what the refused writes aimed at is untouched; the legitimate ones landed.
reset role;
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid and filter = '{"m":"orig"}'), 2,
                    '[V1] tenant A''s two original jobs are unchanged (no marker, not moved)');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid and filter = '{"m":"marked"}'), 1,
                    '[V2] tenant B''s own job carries the marker (the positive control landed)');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 5,
                    '[V3] tenant A has its two jobs plus the three staff queued ([W1], [P1], [P2]), and nothing else was added');
select ej_assert_eq((select count(*) from export_job where tenant_id = :'tb'::uuid), 1,
                    '[V4] tenant B still has exactly its one job');

-- Staff of tenant A can delete (002 grants it); the unconditioned DELETE removes exactly its own jobs.
set role portico_app;
select ej_ctx(:'tb', 'staff', '');
select ej_run($q$delete from export_job$q$) as r \gset
select ej_assert_text(:'r', 'rows=1', '[W12] staff of tenant B''s unconditioned DELETE removes exactly its own job');
reset role;
select ej_assert_eq((select count(*) from export_job where tenant_id = :'ta'::uuid), 5, '[V5] tenant A''s jobs all survived tenant B''s DELETE');

-- ---------------------------------------------------------------- cleanup (superuser)
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');
drop function ej_run(text);
drop function ej_ctx(text, text, text);
drop function ej_assert_text(text, text, text);
drop function ej_assert_eq(bigint, bigint, text);
