-- Export RETENTION (W5.3, PILOT-READINESS gap 26): the three scanner-only functions the sweep in the scanner process asks, in migration 013.
--   export_purge_candidates(tenant, limit)   the jobs whose ZIP may go: complete more than 1 hour ago (the download window), failed and an hour old, or running with attempts
--                                            exhausted and a lease that ran out more than 15 minutes ago; purged_at is null
--   export_purge_mark(tenant, job, deleted)  records purged_at and, when a file was deleted, ONE export.purged audit row (system actor, never a key); idempotent
--   export_part_purgeable(tenant, names)     which <job>.<attempt>.zip.part names may be deleted: any whose attempt is not a running job's live one (lease within the 15 minute grace)
-- Tags: [E*] who may execute, [G*] column rights, [C*] candidates, [I*] tenant isolation, [M*] mark, [P*] parts. Acting as the worker is SET SESSION AUTHORIZATION portico_scanner.
-- The mutants that must each be killed by a NAMED assertion of this file are in db/tests/export_013_mutants.sh (killers written R:FAIL [x]).
\set ON_ERROR_STOP on
\set to_priv    'reset session authorization; reset role;'
\set to_scanner 'reset session authorization; reset role; set session authorization portico_scanner;'
\set to_app     'reset session authorization; reset role; set role portico_app;'

do $pre$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 'er\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $pre$;

create function er_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then raise exception 'FAIL % : expected %, got %', label, expected, actual; end if;
  raise notice 'pass  %', label;
end $fn$;
create function er_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : not true', label; end if;
  raise notice 'pass  %', label;
end $fn$;
create function er_text(actual text, expected_like text, label text)
returns void language plpgsql as $fn$
begin
  if actual is null or actual not like expected_like then raise exception 'FAIL % : expected like [%], got [%]', label, expected_like, actual; end if;
  raise notice 'pass  %', label;
end $fn$;
create function er_ctx(p_tenant text, p_actor text default '')
returns void language plpgsql as $fn$
begin
  perform set_config('app.staff_id', '', false);
  perform set_config('app.tenant_id', coalesce(p_tenant, ''), false);
  perform set_config('app.actor_type', coalesce(p_actor, ''), false);
  perform set_config('app.account_id', '', false);
end $fn$;
create function er_val(p_sql text)
returns text language plpgsql as $fn$
declare r text;
begin
  execute p_sql into r;
  return r;
exception when others then
  return 'err=' || sqlstate || ': ' || sqlerrm;
end $fn$;
-- the job ids the candidates function returns for a tenant, sorted, as one text
create function er_candidates(p_tenant text)
returns text language plpgsql as $fn$
begin
  return coalesce((select string_agg(c.job_id::text, ',' order by c.job_id) from export_purge_candidates(p_tenant::uuid) c), '');
end $fn$;

-- ---------------------------------------------------------------- fixture (superuser)
delete from tenant where slug like 'er-%';
select 'er-' || substr(md5(random()::text), 1, 8) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'ER A'), (:'slug' || '-b', 'ER B'), (:'slug' || '-c', 'ER C'), (:'slug' || '-d', 'ER D'), (:'slug' || '-e', 'ER E'), (:'slug' || '-f', 'ER F'), (:'slug' || '-g', 'ER G');
select (select id::text from tenant where slug = :'slug' || '-a') as ta, (select id::text from tenant where slug = :'slug' || '-b') as tb,
       (select id::text from tenant where slug = :'slug' || '-c') as tc, (select id::text from tenant where slug = :'slug' || '-d') as td,
       (select id::text from tenant where slug = :'slug' || '-e') as te, (select id::text from tenant where slug = :'slug' || '-f') as tf,
       (select id::text from tenant where slug = :'slug' || '-g') as tg \gset
insert into staff_user (tenant_id, email, password_hash, display_name, role)
  select id, 'admin@' || slug || '.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug like :'slug' || '-%';
-- Tenant A: complete jobs completed 2 h, 65 min, 55 min and 5 min ago, and failed jobs 2 h old and fresh. (One OPEN job per tenant is the schema's rule: the open ones are in C to F.)
select gen_random_uuid()::text as ja_old, gen_random_uuid()::text as ja_65, gen_random_uuid()::text as ja_55, gen_random_uuid()::text as ja_new,
       gen_random_uuid()::text as ja_fail_old, gen_random_uuid()::text as ja_fail_new, gen_random_uuid()::text as jb_old,
       gen_random_uuid()::text as jc_run, gen_random_uuid()::text as jd_queued, gen_random_uuid()::text as je_run, gen_random_uuid()::text as jf_run, gen_random_uuid()::text as jg_run \gset
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, attempts, created_at, completed_at)
  select v.id::uuid, t.id, u.id, 'full', 'csv', 'complete', 'exports/' || t.id || '/' || v.id || '.zip', 5, 1, now() - v.age - interval '5 minutes', now() - v.age
  from (values (:'ja_old', interval '2 hours', :'ta'), (:'ja_65', interval '65 minutes', :'ta'), (:'ja_55', interval '55 minutes', :'ta'), (:'ja_new', interval '5 minutes', :'ta'),
               (:'jb_old', interval '2 hours', :'tb')) v(id, age, tenant)
  join tenant t on t.id = v.tenant::uuid join staff_user u on u.tenant_id = t.id;
insert into export_job (id, tenant_id, requested_by, scope, format, status, failure_code, attempts, created_at)
  select v.id::uuid, t.id, u.id, 'full', 'csv', 'failed', 'storage_error', 1, now() - v.age
  from (values (:'ja_fail_old', interval '2 hours', :'ta'), (:'ja_fail_new', interval '1 minute', :'ta')) v(id, age, tenant)
  join tenant t on t.id = v.tenant::uuid join staff_user u on u.tenant_id = t.id;
insert into export_job (id, tenant_id, requested_by, scope, format, status, attempts, lease_until)   -- C: running, attempts exhausted, lease ran out 30 min ago
  select :'jc_run'::uuid, t.id, u.id, 'full', 'csv', 'running', 3, now() - interval '30 minutes' from tenant t join staff_user u on u.tenant_id = t.id where t.id = :'tc'::uuid;
insert into export_job (id, tenant_id, requested_by, scope, format, status)                           -- D: queued
  select :'jd_queued'::uuid, t.id, u.id, 'full', 'csv', 'queued' from tenant t join staff_user u on u.tenant_id = t.id where t.id = :'td'::uuid;
insert into export_job (id, tenant_id, requested_by, scope, format, status, attempts, lease_until)   -- E: running, attempts exhausted, lease ran out only 5 min ago (inside the grace)
  select :'je_run'::uuid, t.id, u.id, 'full', 'csv', 'running', 3, now() - interval '5 minutes' from tenant t join staff_user u on u.tenant_id = t.id where t.id = :'te'::uuid;
insert into export_job (id, tenant_id, requested_by, scope, format, status, attempts, lease_until)   -- F: running attempt 2 with a LIVE lease
  select :'jf_run'::uuid, t.id, u.id, 'full', 'csv', 'running', 2, now() + interval '2 minutes' from tenant t join staff_user u on u.tenant_id = t.id where t.id = :'tf'::uuid;
insert into export_job (id, tenant_id, requested_by, scope, format, status, attempts, lease_until)   -- G: running attempt 1 (attempts NOT used up), lease ran out 30 min ago: a re-claim is still to come
  select :'jg_run'::uuid, t.id, u.id, 'full', 'csv', 'running', 1, now() - interval '30 minutes' from tenant t join staff_user u on u.tenant_id = t.id where t.id = :'tg'::uuid;
select er_eq((select count(*) from export_job where tenant_id in (:'ta'::uuid, :'tb'::uuid, :'tc'::uuid, :'td'::uuid, :'te'::uuid, :'tf'::uuid, :'tg'::uuid)), 12, '[F1] fixture: twelve jobs in seven tenants');

select array['export_purge_candidates(uuid,integer)', 'export_purge_mark(uuid,uuid,boolean)', 'export_part_purgeable(uuid,text[])'] as sigs \gset

-- ================================================================ [E] who may execute, [G] column rights
select er_eq((select count(*) from unnest(:'sigs'::text[]) s where to_regprocedure(s) is not null and has_function_privilege('portico_scanner', to_regprocedure(s), 'execute')), 3,
  '[E1] portico_scanner can execute all three retention functions');
select er_eq((select count(*) from unnest(:'sigs'::text[]) s where has_function_privilege('portico_app', to_regprocedure(s), 'execute') or has_function_privilege('portico_auth', to_regprocedure(s), 'execute')
                                                              or has_function_privilege('public', to_regprocedure(s), 'execute')), 0,
  '[E2] neither the request path, nor sign-in, nor PUBLIC can execute any of them: a request must not be able to delete export files');
select er_eq((select count(*) from unnest(:'sigs'::text[]) s join pg_proc p on p.oid = to_regprocedure(s)
              where p.prosecdef and pg_get_userbyid(p.proowner) = 'portico_definer' and p.proconfig @> array['search_path=pg_catalog, public, pg_temp']), 3,
  '[E3] all three are security definer, owned by portico_definer, with the search_path pinned');
select er_eq((select count(*) from role_execute_pin where role_name = 'portico_scanner' and signature = any (:'sigs'::text[])), 3, '[E4] role_execute_pin pins all three for portico_scanner');
select er_eq((select count(*) from role_execute_pin where role_name <> 'portico_scanner' and signature = any (:'sigs'::text[])), 0, '[E5] and for no other role');
select 'er_probe_' || substr(md5(current_database()), 1, 10) as probe \gset
select format('create role %I nologin', :'probe') where not exists (select 1 from pg_roles where rolname = :'probe') \gexec
grant usage on schema public to :"probe";
grant execute on function export_purge_candidates(uuid, integer), export_purge_mark(uuid, uuid, boolean), export_part_purgeable(uuid, text[]) to :"probe";
select er_ctx(:'ta');
set session authorization :"probe";
select er_val(format('select count(*) from export_purge_candidates(%L::uuid)', :'ta')) as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E6] a login that is not portico_scanner is refused inside export_purge_candidates even holding EXECUTE');
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'ta', :'ja_old')) as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E7] and inside export_purge_mark');
select er_val(format('select count(*) from export_part_purgeable(%L::uuid, array[]::text[])', :'ta')) as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E8] and inside export_part_purgeable');
:to_priv
revoke execute on function export_purge_candidates(uuid, integer), export_purge_mark(uuid, uuid, boolean), export_part_purgeable(uuid, text[]) from :"probe";
revoke usage on schema public from :"probe";
drop role :"probe";
select er_text((select string_agg(a.attname, ', ' order by a.attname) from pg_attribute a
                where a.attrelid = 'export_job'::regclass and a.attnum > 0 and not a.attisdropped and has_column_privilege('portico_definer', a.attrelid, a.attnum, 'update')),
  'attempts, completed_at, failure_code, lease_until, opens, purged_at, row_count, status, storage_key',
  '[G1] the definer may UPDATE purged_at and the eight columns it already had, nothing else');
select er_true(has_column_privilege('portico_definer', 'export_job', 'purged_at', 'select') and not has_column_privilege('portico_app', 'export_job', 'purged_at', 'select'),
  '[G2] the definer reads purged_at; the request path does not (nothing about retention reaches the API)');

-- ================================================================ [C] candidates, [I] isolation (tenant A)
select er_ctx(:'ta');
:to_scanner
select er_candidates(:'ta') as cand \gset
:to_priv
select er_text(:'cand', (select string_agg(x, ',' order by x) from unnest(array[:'ja_old', :'ja_65', :'ja_fail_old']) x), '[C1] tenant A: the complete jobs finished over an hour ago and the failed job an hour old are candidates, and only they');
select er_true(position(:'ja_55' in :'cand') = 0 and position(:'ja_new' in :'cand') = 0, '[C2] a job completed 55 or 5 minutes ago is inside the download window: not a candidate');
select er_true(position(:'ja_fail_new' in :'cand') = 0, '[C3] a failed job a minute old is not a candidate (a worker that was cut off may still publish its file)');
:to_scanner
select er_val(format('select count(*) from export_purge_candidates(%L::uuid, 2)', :'ta')) as lim \gset
:to_priv
select er_text(:'lim', '2', '[C9] the limit argument bounds the list (three candidates, a limit of 2: two)');
select er_true(position(:'jb_old' in :'cand') = 0, '[I1] tenant B''s two-hour-old export is not tenant A''s candidate');
:to_scanner
select er_text(er_val(format('select count(*) from export_purge_candidates(%L::uuid)', :'tb')), 'err=42501: tenant_mismatch%', '[I2] a connection opened for tenant A cannot list tenant B''s candidates (tenant_mismatch)');
:to_priv
select er_ctx(:'tb');
:to_scanner
select er_candidates(:'tb') as candb \gset
:to_priv
select er_text(:'candb', :'jb_old', '[I3] tenant B''s own connection lists tenant B''s export, and only it');
select er_ctx(:'tc');
:to_scanner
select er_candidates(:'tc') as candc \gset
:to_priv
select er_text(:'candc', :'jc_run', '[C4] a running job whose attempts are exhausted and whose lease ran out 30 minutes ago is a candidate (its file, if any, is orphaned)');
select er_ctx(:'td');
:to_scanner
select er_candidates(:'td') as candd \gset
:to_priv
select er_text(:'candd', '', '[C5] a queued job is never a candidate');
select er_ctx(:'te');
:to_scanner
select er_candidates(:'te') as cande \gset
:to_priv
select er_text(:'cande', '', '[C6] a running job whose lease ran out only 5 minutes ago is inside the grace: not a candidate');
select er_ctx(:'tf');
:to_scanner
select er_candidates(:'tf') as candf \gset
:to_priv
select er_text(:'candf', '', '[C7] a running job with a live lease is never a candidate');
select er_ctx(:'tg');
:to_scanner
select er_candidates(:'tg') as candg \gset
:to_priv
select er_text(:'candg', '', '[C8] a running job whose lease ran out long ago but whose attempts are NOT used up is not a candidate (export_claim will take it again)');

-- ================================================================ [M] mark
select er_ctx(:'ta');
:to_scanner
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'ta', :'ja_old')) as m1 \gset
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'ta', :'ja_old')) as m2 \gset
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'ta', :'ja_new')) as m3 \gset
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, false)', :'ta', :'ja_fail_old')) as m4 \gset
select er_val(format('select export_purge_mark(%L::uuid, gen_random_uuid(), true)', :'ta')) as m5 \gset
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'tb', :'ja_65')) as m6 \gset
:to_priv
select er_text(:'m1', 'purged', '[M1] a candidate whose file was deleted is marked purged');
select er_text(:'m2', 'already_purged', '[M2] marking it again is idempotent: already_purged');
select er_true((select j.purged_at is not null from export_job j where j.id = :'ja_old'::uuid), '[M3] the row says purged_at');
select er_eq((select count(*) from audit_event where entity_id = :'ja_old'::uuid and action = 'export.purged' and actor_type = 'system'), 1, '[M4] ONE export.purged audit row, written by the system, however many times it was marked');
select er_eq((select count(*) from audit_event a where a.tenant_id in (:'ta'::uuid, :'tb'::uuid) and a.action = 'export.purged' and a.after::text like '%exports/%'), 0, '[M5] and the audit row carries no storage key');
select er_text(:'m3', 'err=22023: export_not_purgeable%', '[M6] a job still inside the window cannot be marked purged (the database decides, not the sweep)');
select er_text(:'m4', 'purged', '[M7] a failed job is marked purged with no file deleted');
select er_eq((select count(*) from audit_event where entity_id = :'ja_fail_old'::uuid and action = 'export.purged'), 0, '[M8] and then no export.purged row is written: nothing was purged');
select er_text(:'m5', 'err=22023: export_not_available%', '[M9] an unknown job is refused');
select er_text(:'m6', 'err=42501: tenant_mismatch%', '[M10] marking tenant B''s job under tenant A''s connection is refused');
select er_true((select j.purged_at is null from export_job j where j.id = :'ja_65'::uuid), '[M11] and tenant B''s tenant-A-named job is untouched');
select er_ctx(:'ta');
:to_scanner
select er_candidates(:'ta') as cand2 \gset
:to_priv
select er_text(:'cand2', :'ja_65', '[M12] after the marks only the unmarked candidate is left');

-- ================================================================ [P] parts
select er_ctx(:'tf');
:to_scanner
select coalesce(string_agg(n, ','  order by n), '') as pf from export_part_purgeable(:'tf'::uuid, array[:'jf_run' || '.2.zip.part', :'jf_run' || '.1.zip.part']) n \gset
:to_priv
select er_text(:'pf', :'jf_run' || '.1.zip.part', '[P1] the live attempt''s part (running, attempt 2, live lease) is NOT purgeable; the stale attempt 1''s is');
select er_ctx(:'te');
:to_scanner
select coalesce(string_agg(n, ','), '') as pe from export_part_purgeable(:'te'::uuid, array[:'je_run' || '.3.zip.part']) n \gset
:to_priv
select er_text(:'pe', '', '[P2] a part whose lease ran out 5 minutes ago is inside the grace: not purgeable (a stalled worker may resume)');
select er_ctx(:'tc');
:to_scanner
select coalesce(string_agg(n, ','), '') as pc from export_part_purgeable(:'tc'::uuid, array[:'jc_run' || '.3.zip.part']) n \gset
:to_priv
select er_text(:'pc', :'jc_run' || '.3.zip.part', '[P3] a part whose lease ran out 30 minutes ago is purgeable');
select er_ctx(:'ta');
:to_scanner
select coalesce(string_agg(n, ',' order by n), '') as pa from export_part_purgeable(:'ta'::uuid, array[:'ja_new' || '.1.zip.part', :'ja_fail_new' || '.1.zip.part']) n \gset
select coalesce(string_agg(n, ','), '') as pbad from export_part_purgeable(:'ta'::uuid, array[
  gen_random_uuid()::text || '.1.zip.part',                  -- a job that does not exist
  :'jb_old' || '.1.zip.part',                                -- another tenant's job
  'x.1.zip.part', '../' || :'ja_old' || '.1.zip.part', :'ja_old' || '.zip', :'ja_old' || '.1.zip.part.bak', :'ja_old' || '.a.zip.part', :'ja_old' || '.1.zip.part' || chr(10)]) n \gset
:to_priv
select er_text(:'pa', (select string_agg(x, ',' order by x) from unnest(array[:'ja_new' || '.1.zip.part', :'ja_fail_new' || '.1.zip.part']) x),
  '[P4] a part of a finished or failed job (no running live attempt) is purgeable, whatever the job''s age');
select er_text(:'pbad', '', '[P5] nothing is returned for an unknown job, another tenant''s job, or a name that is not exactly <job>.<attempt>.zip.part');
:to_scanner
select er_text(er_val(format('select count(*) from export_part_purgeable(%L::uuid, array[]::text[])', :'tb')), 'err=42501: tenant_mismatch%', '[P6] naming tenant B under tenant A''s connection is refused');
select er_text(er_val(format('select count(*) from export_part_purgeable(%L::uuid, (select array_agg(g::text) from generate_series(1, 1001) g))', :'ta')), 'err=22023: too_many_names%', '[P7] more than 1000 names in one call is refused');
:to_priv

-- ================================================================ cleanup
delete from audit_event where tenant_id in (:'ta'::uuid, :'tb'::uuid, :'tc'::uuid, :'td'::uuid, :'te'::uuid, :'tf'::uuid, :'tg'::uuid);
delete from tenant where slug like :'slug' || '-%';
select er_eq((select count(*) from tenant where slug like 'er-%'), 0, '[Z1] the suite removed everything it seeded');
