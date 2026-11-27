-- Export RETENTION (W5.3, PILOT-READINESS gap 26): the three scanner-only functions the sweep in the scanner process asks, in migration 013.
--   (round 1 follow-ups: no running arm, a keyset cursor, export_purge_tenants, no export without an audit row, guarded casts, constants that agree across 012, 013 and export_claim)
--   export_purge_candidates(tenant, limit, after)  the jobs whose ZIP may go, by id after the cursor: complete more than 1 hour ago (the download window), or failed and an hour old
--                                            (export_claim turns an exhausted running job into one); purged_at is null. A RUNNING job is never a candidate.
--   export_purge_tenants()                   the tenants that have a candidate
--   export_purge_mark(tenant, job, deleted)  records purged_at and ONE audit row for a complete job: export.purged (a file was deleted) or export.purge_file_absent (none was); idempotent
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

-- the candidates one at a time through the keyset cursor (limit 1, after the previous id): the ids in the order the cursor walks them (a cursor that does not advance repeats the first)
create function er_page(p_tenant text)
returns text language plpgsql as $fn$
declare v_after uuid := null; v_job uuid; v_out text := ''; v_n integer := 0;
begin
  loop
    v_job := null;
    select c.job_id into v_job from export_purge_candidates(p_tenant::uuid, 1, v_after) c;
    exit when v_job is null or v_n >= 10;
    v_out := v_out || case when v_out = '' then '' else ',' end || v_job::text;
    v_after := v_job; v_n := v_n + 1;
  end loop;
  return v_out;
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

select array['export_purge_candidates(uuid,integer,uuid)', 'export_purge_mark(uuid,uuid,boolean)', 'export_part_purgeable(uuid,text[])', 'export_purge_tenants()'] as sigs \gset

-- ================================================================ [E] who may execute, [G] column rights
select er_eq((select count(*) from unnest(:'sigs'::text[]) s where to_regprocedure(s) is not null and has_function_privilege('portico_scanner', to_regprocedure(s), 'execute')), 4,
  '[E1] portico_scanner can execute all four retention functions');
select er_eq((select count(*) from unnest(:'sigs'::text[]) s where has_function_privilege('portico_app', to_regprocedure(s), 'execute') or has_function_privilege('portico_auth', to_regprocedure(s), 'execute')
                                                              or has_function_privilege('public', to_regprocedure(s), 'execute')), 0,
  '[E2] neither the request path, nor sign-in, nor PUBLIC can execute any of them: a request must not be able to delete export files');
select er_eq((select count(*) from unnest(:'sigs'::text[]) s join pg_proc p on p.oid = to_regprocedure(s)
              where p.prosecdef and pg_get_userbyid(p.proowner) = 'portico_definer' and p.proconfig @> array['search_path=pg_catalog, public, pg_temp']), 4,
  '[E3] all four are security definer, owned by portico_definer, with the search_path pinned');
select er_eq((select count(*) from role_execute_pin where role_name = 'portico_scanner' and signature = any (:'sigs'::text[])), 4, '[E4] role_execute_pin pins all four for portico_scanner');
select er_eq((select count(*) from role_execute_pin where role_name <> 'portico_scanner' and signature = any (:'sigs'::text[])), 0, '[E5] and for no other role');
select 'er_probe_' || substr(md5(current_database()), 1, 10) as probe \gset
select format('create role %I nologin', :'probe') where not exists (select 1 from pg_roles where rolname = :'probe') \gexec
grant usage on schema public to :"probe";
grant execute on function export_purge_candidates(uuid, integer, uuid), export_purge_mark(uuid, uuid, boolean), export_part_purgeable(uuid, text[]), export_purge_tenants() to :"probe";
select er_ctx(:'ta');
set session authorization :"probe";
select er_val(format('select count(*) from export_purge_candidates(%L::uuid)', :'ta')) as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E6] a login that is not portico_scanner is refused inside export_purge_candidates even holding EXECUTE');
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'ta', :'ja_old')) as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E7] and inside export_purge_mark');
select er_val(format('select count(*) from export_part_purgeable(%L::uuid, array[]::text[])', :'ta')) as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E8] and inside export_part_purgeable');
select er_val('select count(*) from export_purge_tenants()') as r \gset
select er_text(:'r', 'err=42501: scanner_only%', '[E9] and inside export_purge_tenants');
:to_priv
revoke execute on function export_purge_candidates(uuid, integer, uuid), export_purge_mark(uuid, uuid, boolean), export_part_purgeable(uuid, text[]), export_purge_tenants() from :"probe";
revoke usage on schema public from :"probe";
drop role :"probe";
select er_text((select string_agg(a.attname, ', ' order by a.attname) from pg_attribute a
                where a.attrelid = 'export_job'::regclass and a.attnum > 0 and not a.attisdropped and has_column_privilege('portico_definer', a.attrelid, a.attnum, 'update')),
  'attempts, completed_at, failure_code, lease_until, opens, purged_at, row_count, status, storage_key',
  '[G1] the definer may UPDATE purged_at and the eight columns it already had, nothing else');
select er_true(has_column_privilege('portico_definer', 'export_job', 'purged_at', 'select') and not has_column_privilege('portico_app', 'export_job', 'purged_at', 'select'),
  '[G2] the definer reads purged_at; the request path does not (nothing about retention reaches the API)');

-- ================================================================ [K] the constants agree, [X] the index
-- The 1 hour window, the 15 minute grace and the attempt limit are each named in more than one function; these read them out of the function texts and compare.
select er_true(
  (select substring(pg_get_functiondef(to_regprocedure('export_download_open(uuid,uuid,integer)')) from 'completed_at < now\(\) - interval ''([^'']+)''') = '1 hour'
      and substring(pg_get_functiondef(to_regprocedure('export_purge_candidates(uuid,integer,uuid)')) from 'c_window\s+constant interval := interval ''([^'']+)''') = '1 hour'
      and substring(pg_get_functiondef(to_regprocedure('export_purge_mark(uuid,uuid,boolean)')) from 'c_window\s+constant interval := interval ''([^'']+)''') = '1 hour'),
  '[K1] the download window (012''s export_expired) and the purge window of export_purge_candidates and export_purge_mark are the same hour: nothing still downloadable is a candidate');
select er_true(
  (select substring(pg_get_functiondef(to_regprocedure('export_request(uuid,text,text,integer)')) from 'c_abandon_after\s+constant interval := interval ''([^'']+)''') = '15 minutes'
      and substring(pg_get_functiondef(to_regprocedure('export_part_purgeable(uuid,text[])')) from 'c_grace\s+constant interval := interval ''([^'']+)''') = '15 minutes'),
  '[K2] the 15 minutes after which export_request abandons a lapsed lease and the grace of export_part_purgeable are the same');
select er_true(
  (select substring(pg_get_functiondef(to_regprocedure('export_claim(uuid,integer)')) from 'c_max_attempts\s+constant integer := ([0-9]+)') = '3'
      and not exists (select 1 from pg_proc p where p.proname in ('export_purge_candidates', 'export_purge_mark', 'export_part_purgeable', 'export_purge_tenants')
                        and (pg_get_functiondef(p.oid) like '%c_attempts%' or pg_get_functiondef(p.oid) like '%c_max_attempts%'))),
  '[K3] the attempt limit (3) is named in export_claim alone: no retention function restates it (export_claim turns an exhausted job into a failed one, and the failed arm purges it)');
select er_true(exists (select 1 from pg_indexes where schemaname = 'public' and tablename = 'export_job' and indexname = 'export_job_unpurged_idx'
                         and indexdef like '%(tenant_id, id)%' and indexdef like '%purged_at IS NULL%'),
  '[X1] export_job has a partial (tenant_id, id) index on the rows not yet purged, the column order of the candidates query (tenant, id > cursor, order by id): the sweep range-scans the unpurged rows only, with no sort, however many exports the tenant has made');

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
:to_scanner
select er_page(:'ta') as pg \gset
:to_priv
select er_text(:'pg', :'cand', '[C11] the keyset cursor (after = the last id seen) walks the three candidates one page at a time, in id order, each once: a stuck candidate cannot hold back the ones after it');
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
select er_text(:'candc', '', '[C4] a RUNNING job is never a candidate, even with its attempts used up and its lease 30 minutes gone: a stalled worker may revive, complete and leave a file the purge would then never see');
:to_scanner
select er_val(format('select count(*) from export_claim(%L::uuid, 120)', :'tc')) as cl \gset
:to_priv
select er_text((select j.status || '/' || j.failure_code from export_job j where j.id = :'jc_run'::uuid), 'failed/attempts_exhausted', '[C10a] export_claim turns the exhausted running job into a failed one (attempts_exhausted)');
:to_scanner
select er_candidates(:'tc') as candc1 \gset
:to_priv
select er_text(:'candc1', '', '[C10b] and, failed a moment ago, it is not yet a candidate (a worker that was cut off may still publish its file)');
update export_job set created_at = now() - interval '2 hours' where id = :'jc_run'::uuid;
:to_scanner
select er_candidates(:'tc') as candc2 \gset
:to_priv
select er_text(:'candc2', :'jc_run', '[C10] an hour later the failed job is a candidate: the failed arm covers what the running arm used to');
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

-- ================================================================ [Q] which tenants have a candidate
select er_ctx('');
:to_scanner
select coalesce(string_agg(t.tenant_id::text, ',' order by t.tenant_id::text), '') as qt
  from export_purge_tenants() t where t.tenant_id in (:'ta'::uuid, :'tb'::uuid, :'tc'::uuid, :'td'::uuid, :'te'::uuid, :'tf'::uuid, :'tg'::uuid) \gset
:to_priv
select er_text(:'qt', (select string_agg(x, ',' order by x) from unnest(array[:'ta', :'tb', :'tc']) x),
  '[Q1] export_purge_tenants names the tenants that have a candidate (A, B and C) and not the ones with a queued, live, or recently lapsed job only (D, E, F, G)');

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
select er_eq((select count(*) from audit_event a where a.tenant_id in (:'ta'::uuid, :'tb'::uuid) and a.action in ('export.purged', 'export.purge_file_absent') and a.after::text like '%exports/%'), 0, '[M5] and no audit row of the purge carries a storage key');
select er_text(:'m3', 'err=22023: export_not_purgeable%', '[M6] a job still inside the window cannot be marked purged (the database decides, not the sweep)');
select er_text(:'m4', 'purged', '[M7] a failed job is marked purged with no file deleted');
select er_eq((select count(*) from audit_event where entity_id = :'ja_fail_old'::uuid and action like 'export.purge%'), 0, '[M8] and then no audit row of the purge, of either kind, is written for a failed job: nothing was purged');
select er_text(:'m5', 'err=22023: export_not_available%', '[M9] an unknown job is refused');
select er_text(:'m6', 'err=42501: tenant_mismatch%', '[M10] marking tenant B''s job under tenant A''s connection is refused');
select er_true((select j.purged_at is null from export_job j where j.id = :'ja_65'::uuid), '[M11] and tenant B''s tenant-A-named job is untouched');
select er_ctx(:'ta');
:to_scanner
select er_candidates(:'ta') as cand2 \gset
:to_priv
select er_text(:'cand2', :'ja_65', '[M12] after the marks only the unmarked candidate is left');
-- a complete job whose file was already gone (deleted = false): purged, and still exactly ONE audit row, of its own kind
:to_scanner
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, false)', :'ta', :'ja_65')) as m14 \gset
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, false)', :'ta', :'ja_65')) as m15 \gset
:to_priv
select er_text(:'m14', 'purged', '[M14] a complete job with no file to delete is marked purged');
select er_eq((select count(*) from audit_event where entity_id = :'ja_65'::uuid and action = 'export.purge_file_absent' and actor_type = 'system'), 1,
  '[M15] and ONE export.purge_file_absent audit row is written, by the system (no purged complete job without an audit row)');
select er_eq((select count(*) from audit_event where entity_id = :'ja_65'::uuid and action = 'export.purged'), 0, '[M16] and no export.purged row: no file was purged');
select er_true(:'m15' = 'already_purged' and (select count(*) from audit_event where entity_id = :'ja_65'::uuid and action in ('export.purged', 'export.purge_file_absent')) = 1,
  '[M17] marking it again is already_purged and writes nothing more');
select er_eq((select count(*) from (select j.id from export_job j left join audit_event a on a.entity_id = j.id and a.action in ('export.purged', 'export.purge_file_absent')
                                    where j.id in (:'ja_old'::uuid, :'ja_65'::uuid) group by j.id having count(a.id) <> 1) bad), 0,
  '[M18] every purged complete job of tenant A has exactly one audit row of the purge');
select er_eq((select count(*) from audit_event a where a.tenant_id = :'ta'::uuid and a.action like 'export.purge%' and a.after::text like '%exports/%'), 0,
  '[M19] and no audit row of the purge, of either kind, carries a storage key');
select er_ctx(:'tg');
:to_scanner
select er_val(format('select export_purge_mark(%L::uuid, %L::uuid, true)', :'tg', :'jg_run')) as m13 \gset
:to_priv
select er_text(:'m13', 'err=22023: export_not_purgeable%', '[M13] a RUNNING job cannot be marked purged, whatever its lease (the database re-decides, and it has no running arm)');
select er_ctx('');
:to_scanner
select er_val(format('select count(*) from export_purge_tenants() t where t.tenant_id = %L::uuid', :'ta')) as qa \gset
select er_val(format('select count(*) from export_purge_tenants() t where t.tenant_id = %L::uuid', :'tb')) as qb \gset
:to_priv
select er_true(:'qa' = '0' and :'qb' = '1', '[Q2] once tenant A''s last candidate is marked it leaves export_purge_tenants; tenant B, whose candidate is unmarked, stays');

-- ================================================================ [P] parts
-- [P0] the casts are guarded by the name test: a name that is not <uuid>.<attempt>.zip.part never reaches substr(...)::uuid or split_part(...)::integer, whatever order the planner picks
select er_ctx(:'ta');
:to_scanner
select er_val(format('select count(*) from export_part_purgeable(%L::uuid, array[%L, %L, %L])', :'ta', 'zzzzzzzz-zzzz-zzzz-zzzz-zzzzzzzzzzzz.1.zip.part',
         :'ja_new' || '.99999999999.zip.part', '00000000-0000-0000-0000-000000000000.1.zip.part')) as r \gset
:to_priv
select er_text(:'r', '0', '[P0] a name with a letter outside hex, one with an attempt too big for an integer, and one for a job that does not exist: refused with no cast error');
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
