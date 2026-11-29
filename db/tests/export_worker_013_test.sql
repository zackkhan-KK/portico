-- Migration 013, the export WORKER side: claim, lease, pages, complete, fail. Contract: the header of db/migrations/013_export_worker.sql.
--
-- What this suite pins, by tag:
--   [E*] WHO MAY EXECUTE: the seven worker functions belong to portico_scanner ALONE (not portico_app, not portico_auth, not PUBLIC), are owned by portico_definer, pinned in
--        role_execute_pin, and a login that is NOT portico_scanner but holds EXECUTE is refused inside the function (session_user, which set_config cannot change).
--   [G*] THE DEFINER'S COLUMN LISTS on export_job (INSERT, SELECT, UPDATE, exactly), the two definer policies, the request path's rights unchanged, and portico_scanner holding
--        no table privilege. [A*] the page functions' RETURN COLUMNS are the documented allow-list, and nothing left out is in them.
--   [P*] the two new policies behave: portico_definer sees and updates export_job rows of the session tenant only.
--   [C*] claim: one claim per job, a LIVE lease is never claimable (the "lease ignored" wall), an EXPIRED lease is, three attempts then attempts_exhausted, the lease bounds.
--   [R*] renew. [F*] the fence: a page read needs the right attempt and a live lease. [T*] TENANT ISOLATION of pages and calls. [K*] keyset pages.
--   [D*] complete (derived key, idempotent, audited without a key), [X*] fail, [W*] export_tenants_with_work, [L*] the whole loop through the request-path functions.
--
-- Concurrency (two sessions) is in db/tests/export_worker_013_check.sh; the mutants that must each be killed by a NAMED assertion of this file are in db/tests/export_013_mutants.sh.
-- Self-seeding under unique slugs ('ew-...'), pre-cleaned, removed at the end. Acting as the worker is SET SESSION AUTHORIZATION portico_scanner, because the functions
-- check session_user (a superuser would pass pg_has_role, so a superuser is not the worker).
\set ON_ERROR_STOP on
\set to_priv    'reset session authorization; reset role;'
\set to_scanner 'reset session authorization; reset role; set session authorization portico_scanner;'
\set to_app     'reset session authorization; reset role; set role portico_app;'
\set to_definer 'reset session authorization; reset role; set role portico_definer;'

do $pre$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 'ew\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $pre$;

create function ew_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then raise exception 'FAIL % : expected %, got %', label, expected, actual; end if;
  raise notice 'pass  %', label;
end $fn$;

create function ew_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : not true', label; end if;
  raise notice 'pass  %', label;
end $fn$;

create function ew_text(actual text, expected_like text, label text)
returns void language plpgsql as $fn$
begin
  if actual is null or actual not like expected_like then raise exception 'FAIL % : expected like [%], got [%]', label, expected_like, actual; end if;
  raise notice 'pass  %', label;
end $fn$;

create function ew_ctx(p_tenant text, p_actor text, p_staff text default '')
returns void language plpgsql as $fn$
begin
  perform set_config('app.staff_id',   coalesce(p_staff, ''), false);
  perform set_config('app.tenant_id',  coalesce(p_tenant, ''), false);
  perform set_config('app.actor_type', coalesce(p_actor, ''), false);
  perform set_config('app.account_id', '', false);
end $fn$;

-- 'ok' or 'err=<sqlstate>: <message>' for a statement run as the current session.
create function ew_run(p_sql text)
returns text language plpgsql as $fn$
begin
  execute p_sql;
  return 'ok';
exception when others then
  return 'err=' || sqlstate || ': ' || sqlerrm;
end $fn$;

-- The single text value a statement returns, or 'err=<sqlstate>: <message>' (so a repeated call that RAISES is a named failure of the assertion that reads it).
create function ew_val(p_sql text)
returns text language plpgsql as $fn$
declare r text;
begin
  execute p_sql into r;
  return r;
exception when others then
  return 'err=' || sqlstate || ': ' || sqlerrm;
end $fn$;

-- ---------------------------------------------------------------- fixture (superuser)
delete from tenant where slug like 'ew-%';
select 'ew-' || substr(md5(random()::text), 1, 8) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'EW A'), (:'slug' || '-b', 'EW B'), (:'slug' || '-c', 'EW C'), (:'slug' || '-d', 'EW D');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb,
       (select id::text from tenant where slug = :'slug' || '-c') as tc,
       (select id::text from tenant where slug = :'slug' || '-d') as td \gset
insert into staff_user (tenant_id, email, password_hash, display_name, role) values
  (:'ta'::uuid, 'sa@ew.test', 'HASH', 'SA', 'staff_admin'), (:'tb'::uuid, 'sb@ew.test', 'HASH', 'SB', 'staff_admin'),
  (:'tc'::uuid, 'sc@ew.test', 'HASH', 'SC', 'staff_admin'), (:'td'::uuid, 'sd@ew.test', 'HASH', 'SD', 'staff_admin');
select (select id::text from staff_user where email = 'sa@ew.test') as sa, (select id::text from staff_user where email = 'sb@ew.test') as sb,
       (select id::text from staff_user where email = 'sc@ew.test') as sc, (select id::text from staff_user where email = 'sd@ew.test') as sd \gset
insert into business_account (tenant_id, email, status) values (:'ta'::uuid, 'acct@ew.test', 'active');
select id::text as acct from business_account where email = 'acct@ew.test' \gset
-- Tenant A: five businesses (one claimed) and three submissions. Tenant B: three businesses and two submissions. They share a form key on purpose.
insert into business (tenant_id, account_id, legal_name, dba, contact_email, contact_phone, city, source) values
  (:'ta'::uuid, :'acct'::uuid, 'A Claimed Bakery', 'Claimed', 'a1@ew.test', '+1 555 0101', 'Lake Forest', 'portal'),
  (:'ta'::uuid, null, 'A Two', null, 'a2@ew.test', null, 'Lake Forest', 'portal'), (:'ta'::uuid, null, 'A Three', null, null, null, null, 'migration'),
  (:'ta'::uuid, null, 'A Four', null, null, null, null, 'staff'), (:'ta'::uuid, null, 'A Five', null, null, null, null, 'portal'),
  (:'tb'::uuid, null, 'B One', null, 'b1@ew.test', null, null, 'portal'), (:'tb'::uuid, null, 'B Two', null, null, null, null, 'portal'), (:'tb'::uuid, null, 'B Three', null, null, null, null, 'portal');
insert into form_definition (tenant_id, key, version, title, schema, is_active) values
  (:'ta'::uuid, 'reg', 1, 'Registration', '{"sections":[]}', true), (:'tb'::uuid, 'reg', 1, 'Registration', '{"sections":[]}', true);
insert into submission (tenant_id, business_id, form_definition_id, form_version, data, submitter_email, status)
  select b.tenant_id, b.id, f.id, 1, jsonb_build_object('legal_name', b.legal_name), 's@ew.test', 'submitted'
  from business b join form_definition f on f.tenant_id = b.tenant_id and f.key = 'reg'
  where b.legal_name in ('A Claimed Bakery', 'A Two', 'A Three', 'B One', 'B Two');
select ew_eq((select count(*) from business where tenant_id = :'ta'::uuid), 5, '[F1] fixture: five tenant A businesses');
select ew_eq((select count(*) from submission where tenant_id = :'ta'::uuid), 3, '[F2] fixture: three tenant A submissions');
select ew_eq((select count(*) from business where tenant_id = :'tb'::uuid) + (select count(*) from submission where tenant_id = :'tb'::uuid), 5, '[F3] fixture: tenant B has its own rows (three businesses, two submissions)');

-- The seven worker functions, by signature.
select array['export_tenants_with_work()', 'export_claim(uuid,integer)', 'export_renew_lease(uuid,uuid,integer,integer)',
             'export_businesses_page(uuid,uuid,integer,uuid,integer)', 'export_submissions_page(uuid,uuid,integer,uuid,integer)',
             'export_complete(uuid,uuid,integer,text,bigint)', 'export_fail(uuid,uuid,integer,text)'] as sigs \gset

-- ================================================================ [E] WHO MAY EXECUTE
select ew_eq((select count(*) from unnest(:'sigs'::text[]) s where to_regprocedure(s) is not null and has_function_privilege('portico_scanner', to_regprocedure(s), 'execute')), 7,
  '[E1] portico_scanner can execute all seven worker functions');
select ew_eq((select count(*) from unnest(:'sigs'::text[]) s where has_function_privilege('portico_app', to_regprocedure(s), 'execute')), 0,
  '[E2] portico_app (the request path) can execute none of them: an EXECUTE granted to it would let a request path claim, read and complete jobs');
select ew_eq((select count(*) from unnest(:'sigs'::text[]) s where has_function_privilege('portico_auth', to_regprocedure(s), 'execute')), 0,
  '[E3] portico_auth can execute none of them');
select ew_eq((select count(*) from unnest(:'sigs'::text[]) s where has_function_privilege('public', to_regprocedure(s), 'execute')), 0,
  '[E4] PUBLIC can execute none of them');
select ew_eq((select count(*) from unnest(:'sigs'::text[]) s join pg_proc p on p.oid = to_regprocedure(s)
              where p.prosecdef and pg_get_userbyid(p.proowner) = 'portico_definer' and p.proconfig @> array['search_path=pg_catalog, public, pg_temp']), 7,
  '[E5] all seven are security definer, owned by portico_definer, with the search_path pinned');
select ew_eq((select count(*) from role_execute_pin where role_name = 'portico_scanner' and signature = any (:'sigs'::text[])), 7,
  '[E6] role_execute_pin pins all seven for portico_scanner');
select ew_eq((select count(*) from role_execute_pin where role_name <> 'portico_scanner' and signature = any (:'sigs'::text[])), 0,
  '[E7] and for no other role');
select ew_ctx(:'ta', '');
:to_app
select ew_run(format('select * from export_claim(%L::uuid)', :'ta')) as r \gset
select ew_text(:'r', 'err=42501: permission denied for function export_claim', '[E8] the request path cannot call export_claim (42501)');
select ew_run(format('select * from export_businesses_page(%L::uuid, gen_random_uuid(), 1)', :'ta')) as r \gset
select ew_text(:'r', 'err=42501: permission denied for function export_businesses_page', '[E9] nor read a page');
:to_priv
-- The SECOND wall, on its own: a login that holds EXECUTE but did not log in as portico_scanner is refused inside the function.
select 'ew_probe_' || substr(md5(current_database()), 1, 10) as probe \gset
select format('create role %I nologin', :'probe') where not exists (select 1 from pg_roles where rolname = :'probe') \gexec
grant usage on schema public to :"probe";
grant execute on function export_claim(uuid, integer), export_tenants_with_work() to :"probe";
select ew_ctx(:'ta', '');
set session authorization :"probe";
select ew_run(format('select * from export_claim(%L::uuid)', :'ta')) as r \gset
select ew_text(:'r', 'err=42501: scanner_only%', '[E10] a login that is not portico_scanner is refused inside export_claim even holding EXECUTE');
select ew_run('select * from export_tenants_with_work()') as r \gset
select ew_text(:'r', 'err=42501: scanner_only%', '[E11] and inside export_tenants_with_work');
:to_priv
revoke execute on function export_claim(uuid, integer), export_tenants_with_work() from :"probe";
revoke usage on schema public from :"probe";
drop role :"probe";

-- ================================================================ [G] the definer's column lists, the policies, the request path unchanged
select ew_text((select string_agg(a.attname, ', ' order by a.attname) from pg_attribute a
                where a.attrelid = 'export_job'::regclass and a.attnum > 0 and not a.attisdropped and has_column_privilege('portico_definer', a.attrelid, a.attnum, 'insert')),
  'format, requested_by, scope, tenant_id', '[G1] the definer may INSERT exactly (tenant_id, requested_by, scope, format) into export_job');
select ew_text((select string_agg(a.attname, ', ' order by a.attname) from pg_attribute a
                where a.attrelid = 'export_job'::regclass and a.attnum > 0 and not a.attisdropped and has_column_privilege('portico_definer', a.attrelid, a.attnum, 'select')),
  'attempts, completed_at, created_at, failure_code, format, id, lease_until, opens, purged_at, requested_by, row_count, scope, status, storage_key, tenant_id',
  '[G2] the definer may SELECT exactly those fifteen columns of export_job (never filter)');
select ew_text((select string_agg(a.attname, ', ' order by a.attname) from pg_attribute a
                where a.attrelid = 'export_job'::regclass and a.attnum > 0 and not a.attisdropped and has_column_privilege('portico_definer', a.attrelid, a.attnum, 'update')),
  'attempts, completed_at, failure_code, lease_until, opens, purged_at, row_count, status, storage_key',
  '[G3] the definer may UPDATE exactly those nine columns of export_job (never tenant_id, requested_by, scope, format, created_at)');
select ew_true(not has_table_privilege('portico_definer', 'export_job', 'select, insert, update, delete'),
  '[G4] the definer holds no table-level privilege on export_job, columns only');
select ew_text((select string_agg(polname::text || ' ' || polcmd::text || ' ' || case when polpermissive then 'P' else 'R' end, ', ' order by polname) from pg_policy
                where polrelid = 'export_job'::regclass and polroles = array[(select oid from pg_roles where rolname = 'portico_definer')]::oid[]),
  'definer_select r P, definer_update w P', '[G5] the definer has exactly two policies on export_job: definer_select (SELECT) and definer_update (UPDATE)');
select ew_true((select pg_get_expr(polqual, polrelid) like '%tenant_id = app_tenant()%' and pg_get_expr(polqual, polrelid) like '%app_actor_type() = ''none''%'
                       and pg_get_expr(polwithcheck, polrelid) like '%tenant_id = app_tenant()%' and pg_get_expr(polwithcheck, polrelid) like '%app_actor_type() = ''none''%'
                from pg_policy where polrelid = 'export_job'::regclass and polname = 'definer_update'),
  '[G6] definer_update is bounded to the session tenant AND to the worker (no actor), using and with check');
select ew_true(exists (select 1 from pg_indexes where schemaname = 'public' and tablename = 'business' and indexdef like '%(tenant_id, id)%')
           and exists (select 1 from pg_indexes where schemaname = 'public' and tablename = 'submission' and indexdef like '%(tenant_id, id)%'),
  '[N1] business and submission each have a (tenant_id, id) index: a page is an index range scan, not a sort of the tenant''s whole book');
select ew_text((select string_agg(a.attname, ', ' order by a.attname) from pg_attribute a
                where a.attrelid = 'export_job'::regclass and a.attnum > 0 and not a.attisdropped and has_column_privilege('portico_app', a.attrelid, a.attnum, 'select')),
  'completed_at, created_at, failure_code, filter, format, id, requested_by, row_count, scope, status, tenant_id',
  '[G7] the request path still reads export_job through 012''s column list (no storage_key, attempts, lease_until, opens)');
select ew_true(not has_any_column_privilege('portico_app', 'export_job', 'insert, update, references') and not has_table_privilege('portico_app', 'export_job', 'delete, truncate'),
  '[G8] the request path still holds no write privilege on export_job');
select ew_eq((select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace
              where n.nspname = 'public' and c.relkind = 'r' and (has_table_privilege('portico_scanner', c.oid, 'select, insert, update, delete, truncate, references, trigger')
                                                                   or has_any_column_privilege('portico_scanner', c.oid, 'select, insert, update, references'))), 0,
  '[G9] portico_scanner holds no privilege on any table: the worker reaches data through the seven functions only');

-- [N2] a PLAN REGRESSION fails here: the cursor must stay a plain  id > p_after  range (a coalesce or an OR on p_after inside the query makes the cached plan filter instead of
-- range-scan: artifacts/w5/w5.2/explain-pages.sh shows the plans). The text of both page functions is checked.
select ew_true((select bool_and(pg_get_functiondef(p.oid) not like '%> coalesce(p_after%' and pg_get_functiondef(p.oid) not like '%p_after is null%' and pg_get_functiondef(p.oid) like '%> p_after%')
                from pg_proc p where p.oid in (to_regprocedure('export_businesses_page(uuid,uuid,integer,uuid,integer)'), to_regprocedure('export_submissions_page(uuid,uuid,integer,uuid,integer)'))),
  '[N2] both page queries compare the cursor as a plain  id > p_after  (no coalesce or "p_after is null" inside the query): the plan stays an index range scan');

-- [A] the page functions' RETURN COLUMNS are the allow-list 012 fixed.
select ew_text((select string_agg(a.attname, ',' order by a.attnum) from pg_proc p, unnest(p.proargnames, p.proargmodes) with ordinality as a(attname, mode, attnum)
                where p.oid = to_regprocedure('export_businesses_page(uuid,uuid,integer,uuid,integer)') and a.mode = 't'),
  'id,legal_name,dba,business_type,naics,contact_name,contact_email,contact_phone,address_line1,address_line2,city,state,postal_code,website,status,source,claimed,created_at,updated_at',
  '[A1] export_businesses_page returns exactly the documented businesses.csv columns, in order');
select ew_text((select string_agg(a.attname, ',' order by a.attnum) from pg_proc p, unnest(p.proargnames, p.proargmodes) with ordinality as a(attname, mode, attnum)
                where p.oid = to_regprocedure('export_submissions_page(uuid,uuid,integer,uuid,integer)') and a.mode = 't'),
  'id,business_id,form_key,form_version,status,submitter_email,submitted_at,reviewed_at,answers', '[A2] export_submissions_page returns exactly the documented submissions.csv columns, in order');
select ew_eq((select count(*) from pg_proc p, unnest(p.proargnames, p.proargmodes) as a(attname, mode)
              where p.oid in (to_regprocedure('export_businesses_page(uuid,uuid,integer,uuid,integer)'), to_regprocedure('export_submissions_page(uuid,uuid,integer,uuid,integer)'))
                and a.mode = 't' and a.attname in ('account_id', 'assigned_to', 'reviewed_by', 'idempotency_key', 'payload_hash', 'password_hash', 'storage_key', 'ip_hash', 'body', 'token_hash')), 0,
  '[A3] nothing 012 left out (account id, assigned_to, reviewed_by, idempotency key, payload hash, storage keys, IP hashes, notes, tokens) is a return column');

-- ================================================================ [P] the new policies
select id::text as ja_seed from (select gen_random_uuid() as id) x \gset
insert into export_job (tenant_id, requested_by, scope, format, status) values (:'ta'::uuid, :'sa'::uuid, 'full', 'csv', 'failed'), (:'tb'::uuid, :'sb'::uuid, 'full', 'csv', 'failed');
select ew_ctx(:'ta', '');
:to_definer
select ew_eq((select count(*) from export_job), 1, '[P1] portico_definer sees export_job rows of the session tenant only (tenant A: one of the two planted jobs)');
select ew_eq((select count(*) from export_job where tenant_id = :'tb'::uuid), 0, '[P2] and none of tenant B''s');
select ew_run('update export_job set status = status') as r \gset
select ew_text(:'r', 'ok', '[P3] an unconditioned UPDATE by the definer runs');
select ew_ctx('', '');
select ew_eq((select count(*) from export_job), 0, '[P4] with no tenant in the session the definer sees no export_job row');
select ew_ctx(:'ta', 'business');
select ew_eq((select count(*) from export_job), 0, '[P7] the definer''s two policies are the WORKER''s alone: with a business actor in the session it sees no export_job row (app_actor_type() = none)');
select ew_ctx(:'ta', '');
:to_priv
select ew_true(not exists (select 1 from export_job where status <> 'failed'), '[P5] fixture check: both planted jobs are still failed (the UPDATE changed nothing)');
select ew_eq((select count(*) from export_job j where j.tenant_id = :'ta'::uuid), 1, '[P6] fixture check: the planted tenant A job is the only one');
delete from export_job where tenant_id in (:'ta'::uuid, :'tb'::uuid);

-- ================================================================ [W], [C], [R]: a request (as the staff admin) and the worker
-- [I1] export_request refuses a transaction that is not READ COMMITTED: its cap recount (and the unique index's wake-up) rely on seeing every committed row, which a
-- repeatable-read snapshot would not (W5.2 round 1, database 9).
begin transaction isolation level repeatable read;
select ew_ctx(:'ta', 'staff', :'sa');
set local role portico_app;
select ew_run(format('select * from export_request(%L::uuid, ''full'', ''csv'', 1000)', :'ta')) as r \gset
reset role;
rollback;
select ew_text(:'r', 'err=0A000: export_requires_read_committed', '[I1] export_request refuses a repeatable-read transaction (the cap recount needs read committed)');

-- [L1] a requested export is QUEUED and stays queued until a worker acts: nothing on the request path completes it.
select ew_ctx(:'ta', 'staff', :'sa');
:to_app
select job_id::text as ja from export_request(:'ta'::uuid, 'full', 'csv', 1000) \gset
:to_priv
select ew_text((select status from export_job where id = :'ja'::uuid), 'queued', '[L1] a requested export is queued, and stays queued: the request path cannot complete it');

-- [W1]..[W4] export_tenants_with_work
select ew_ctx('', '');
:to_scanner
select ew_text((select coalesce(string_agg(tenant_id::text, ',' order by tenant_id), '') from export_tenants_with_work()), :'ta', '[W1] export_tenants_with_work names the tenant with a queued job, and only that tenant');
select ew_text(coalesce(nullif(current_setting('app.tenant_id'), ''), 'none'), 'none', '[W2] and leaves the session tenantless, as it found it');
:to_priv

-- [C1] claim
select ew_ctx(:'ta', '');
:to_scanner
select job_id::text as c_job, attempt as c_att, lease_expires_at as c_lease from export_claim(:'ta'::uuid, 120) \gset
:to_priv
select ew_text(:'c_job', :'ja', '[C1] export_claim returns the queued job');
select ew_eq(:'c_att'::bigint, 1, '[C2] with attempt 1');
select ew_true((select j.status = 'running' and j.attempts = 1 and j.lease_until > now() + interval '100 seconds' and j.lease_until <= now() + interval '121 seconds' from export_job j where j.id = :'ja'::uuid),
  '[C3] the job is running with attempts 1 and a lease of about 120 seconds');
select ew_eq((select count(*) from audit_event where entity_id = :'ja'::uuid and action = 'export.started' and actor_type = 'system' and (after->>'attempt') = '1'), 1,
  '[C4] export.started is audited once, by the system, with the attempt');
-- [C5] a LIVE lease is never claimable: the same worker asking again, or another, gets nothing.
:to_scanner
select ew_eq((select count(*) from export_claim(:'ta'::uuid, 120)), 0, '[C5] a job whose lease is live is not claimable (a second claim gets nothing)');
select ew_text((select coalesce(string_agg(tenant_id::text, ','), '') from export_tenants_with_work()), '', '[W3] and the tenant no longer has work while the lease is live');
:to_priv
-- [C6] another tenant's connection cannot claim this tenant's job.
select ew_ctx(:'tb', '');
:to_scanner
select ew_run(format('select * from export_claim(%L::uuid)', :'ta')) as r \gset
select ew_text(:'r', 'err=42501: tenant_mismatch%', '[C6] a connection opened for tenant B cannot claim for tenant A (tenant_mismatch)');
select ew_eq((select count(*) from export_claim(:'tb'::uuid)), 0, '[C7] and tenant B has nothing to claim');
:to_priv
-- [C8] lease bounds: 1 s becomes 10 s, a million seconds becomes 15 minutes.
update export_job set lease_until = now() - interval '1 second' where id = :'ja'::uuid;
select ew_ctx(:'ta', '');
:to_scanner
select attempt as a2, lease_expires_at as l2 from export_claim(:'ta'::uuid, 1) \gset
:to_priv
select ew_eq(:'a2'::bigint, 2, '[C8] an EXPIRED lease is claimable again, as attempt 2 (a crashed or stalled worker)');
select ew_true(:'l2'::timestamptz > now() + interval '5 seconds' and :'l2'::timestamptz <= now() + interval '11 seconds', '[C9] a requested lease of 1 s is raised to 10 s');
update export_job set lease_until = now() - interval '1 second' where id = :'ja'::uuid;
:to_scanner
select attempt as a3, lease_expires_at as l3 from export_claim(:'ta'::uuid, 1000000) \gset
:to_priv
select ew_true(:'l3'::timestamptz > now() + interval '890 seconds' and :'l3'::timestamptz <= now() + interval '901 seconds', '[C10] a requested lease of a million seconds is cut to 15 minutes');
select ew_eq(:'a3'::bigint, 3, '[C11] attempt 3');

-- [R] renew: attempt 3 is the holder.
:to_scanner
select export_renew_lease(:'ta'::uuid, :'ja'::uuid, 3, 300) as r_ok \gset
select export_renew_lease(:'ta'::uuid, :'ja'::uuid, 2, 300) as r_old \gset
:to_priv
select ew_true(:'r_ok'::boolean, '[R1] the holder (attempt 3) renews its lease');
select ew_true(not :'r_old'::boolean, '[R2] a worker that holds an old attempt (2) renews nothing: it is told false');
select ew_true((select j.lease_until > now() + interval '250 seconds' and j.lease_until <= now() + interval '301 seconds' from export_job j where j.id = :'ja'::uuid), '[R3] the renewed lease moved to about 300 seconds ahead');

-- [F] the fence: page reads need the attempt and a live lease.
select ew_ctx(:'ta', '');
:to_scanner
select ew_run(format('select * from export_businesses_page(%L::uuid, %L::uuid, 2)', :'ta', :'ja')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[F1] a page read with an OLD attempt number is refused (export_lease_lost)');
select ew_run(format('select * from export_submissions_page(%L::uuid, %L::uuid, 2)', :'ta', :'ja')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[F2] the same for the submissions page');
select ew_run(format('select * from export_businesses_page(%L::uuid, gen_random_uuid(), 3)', :'ta')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[F3] an unknown job id is refused the same way');
:to_priv
update export_job set lease_until = now() - interval '1 second' where id = :'ja'::uuid;
:to_scanner
select ew_run(format('select * from export_businesses_page(%L::uuid, %L::uuid, 3)', :'ta', :'ja')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[F4] a worker whose lease has run out is cut off by the database: no page');
select ew_true(not export_renew_lease(:'ta'::uuid, :'ja'::uuid, 3, 300) is distinct from true, '[F5] but it may still renew while nobody has claimed the job (attempt 3 is still the holder)');
:to_priv

-- [T] tenant isolation of pages: A's job, A's rows, none of B's.
select string_agg(id::text, ',') as b_ids from business where tenant_id = :'tb'::uuid \gset
select ew_ctx(:'ta', '');
:to_scanner
select ew_eq((select count(*) from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1000)), 5, '[T1] the businesses page of tenant A''s job has exactly tenant A''s five businesses');
select ew_eq((select count(*) from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1000) p where p.legal_name like 'B %'), 0, '[T2] and none of tenant B''s');
select ew_eq((select count(*) from export_submissions_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1000)), 3, '[T3] the submissions page has exactly tenant A''s three submissions');
select ew_eq((select count(*) from export_submissions_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1000) p where p.business_id = any (string_to_array(:'b_ids', ',')::uuid[])), 0,
  '[T4] none of them belongs to a tenant B business');
select ew_run(format('select * from export_businesses_page(%L::uuid, %L::uuid, 3)', :'tb', :'ja')) as r \gset
select ew_text(:'r', 'err=42501: tenant_mismatch%', '[T5] naming tenant B with a connection opened for tenant A is refused (tenant_mismatch)');
:to_priv
-- ... and the other direction: B's own job reads B's rows, and a job id of tenant B asked about under tenant A's name is refused.
select ew_ctx(:'tb', 'staff', :'sb');
:to_app
select job_id::text as jb from export_request(:'tb'::uuid, 'full', 'csv', 1000) \gset
:to_priv
select ew_ctx(:'tb', '');
:to_scanner
select attempt as ab from export_claim(:'tb'::uuid, 120) \gset
select ew_eq((select count(*) from export_businesses_page(:'tb'::uuid, :'jb'::uuid, :'ab'::integer, null, 1000) p where p.legal_name like 'B %'), 3, '[T6] tenant B''s own job reads tenant B''s three businesses');
select ew_eq((select count(*) from export_submissions_page(:'tb'::uuid, :'jb'::uuid, :'ab'::integer, null, 1000)), 2, '[T7] and its two submissions');
:to_priv
select ew_ctx(:'ta', '');
:to_scanner
select ew_run(format('select * from export_businesses_page(%L::uuid, %L::uuid, 1)', :'ta', :'jb')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[T8] tenant B''s job id asked about under tenant A is refused: a job never yields another tenant''s rows');
:to_priv

-- [K] values and keyset paging (tenant A, attempt 3, lease renewed).
select ew_ctx(:'ta', '');
:to_scanner
select export_renew_lease(:'ta'::uuid, :'ja'::uuid, 3, 300) as r \gset
select ew_true((select p.claimed and p.contact_email = 'a1@ew.test' and p.contact_phone = '+1 555 0101' and p.source = 'portal' from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1000) p where p.legal_name = 'A Claimed Bakery'),
  '[K1] a business with an account is claimed = true, and its values are carried as they are');
select ew_true((select not p.claimed from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1000) p where p.legal_name = 'A Two'), '[K2] a business without an account is claimed = false');
select ew_eq((select count(*) from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 0)), 1, '[K3] a limit of 0 is raised to 1');
select (select id::text from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 2) order by id offset 1 limit 1) as k_after \gset
select ew_eq((select count(*) from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, :'k_after'::uuid, 1000)), 3, '[K4] a page after the second id has the remaining three: keyset paging, no row twice, none skipped');
select ew_eq((select count(distinct p.id) from (select * from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, null, 2)
                                                union all select * from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, :'k_after'::uuid, 2)
                                                union all select * from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3,
                                                  (select q.id from export_businesses_page(:'ta'::uuid, :'ja'::uuid, 3, :'k_after'::uuid, 2) q order by q.id desc limit 1), 2)) p), 5,
  '[K5] three pages of two cover all five businesses exactly once');
select ew_true((select p.form_key = 'reg' and p.form_version = 1 and p.answers like '{%' and p.submitter_email = 's@ew.test' from export_submissions_page(:'ta'::uuid, :'ja'::uuid, 3, null, 1) p),
  '[K6] a submission row carries the form key, version, submitter and the answers as JSON text');
:to_priv

-- [D] complete.
select 'exports/' || :'ta' || '/' || :'ja' || '.zip' as key_a \gset
select ew_ctx(:'ta', '');
:to_scanner
select ew_run(format('select export_complete(%L::uuid, %L::uuid, 3, %L, 8)', :'ta', :'ja', 'exports/' || :'tb' || '/' || :'ja' || '.zip')) as r \gset
select ew_text(:'r', 'err=22023: export_bad_key', '[D1] a key under ANOTHER tenant''s prefix is refused');
select ew_run(format('select export_complete(%L::uuid, %L::uuid, 3, %L, 8)', :'ta', :'ja', 'exports/' || :'ta' || '/' || :'ja' || '.csv')) as r \gset
select ew_text(:'r', 'err=22023: export_bad_key', '[D2] a key that is not the derived one (a .csv, the 012-era shape) is refused: the export is one .zip');
select ew_run(format('select export_complete(%L::uuid, %L::uuid, 3, %L, 8)', :'ta', :'ja', 'exports/' || :'ta' || '/../' || :'tb' || '/x.csv')) as r \gset
select ew_text(:'r', 'err=22023: export_bad_key', '[D3] a path with .. is refused');
select ew_run(format('select export_complete(%L::uuid, %L::uuid, 3, %L, -1)', :'ta', :'ja', :'key_a')) as r \gset
select ew_text(:'r', 'err=22023: export_bad_count', '[D4] a negative row count is refused');
select ew_run(format('select export_complete(%L::uuid, %L::uuid, 2, %L, 8)', :'ta', :'ja', :'key_a')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[D5] an OLD attempt cannot complete the job');
select ew_run(format('select export_complete(%L::uuid, gen_random_uuid(), 3, %L, 8)', :'ta', :'key_a')) as r \gset
select ew_text(:'r', 'err=22023: export_%', '[D6] an unknown job is refused');
select export_complete(:'ta'::uuid, :'ja'::uuid, 3, :'key_a', 8) as d_first \gset
select ew_val(format('select export_complete(%L::uuid, %L::uuid, 3, %L, 8)', :'ta', :'ja', :'key_a')) as d_second \gset
:to_priv
select ew_text(:'d_first', 'completed', '[D7] the holder completes the job with the derived key and a row count');
select ew_true((select j.status = 'complete' and j.storage_key = :'key_a' and j.row_count = 8 and j.completed_at is not null and j.lease_until is null and j.failure_code is null from export_job j where j.id = :'ja'::uuid),
  '[D8] the row says complete, with the key, the count and a completion time, and no lease');
select ew_text(:'d_second', 'already_complete', '[D9] the same completion repeated (the worker lost the reply) is idempotent: already_complete');
select ew_eq((select count(*) from audit_event where entity_id = :'ja'::uuid and action = 'export.completed'), 1, '[D10] and audited ONCE, however many times it was asked');
select ew_true((select (a.after->>'row_count') = '8' and a.actor_type = 'system' from audit_event a where a.entity_id = :'ja'::uuid and a.action = 'export.completed'), '[D11] the audit row carries the row count and the system actor');
select ew_eq((select count(*) from audit_event a where a.tenant_id in (:'ta'::uuid, :'tb'::uuid) and a.after::text like '%exports/%'), 0, '[D12] no audit row of the worker carries a storage key');
select ew_text(ew_val(format('update export_job set storage_key = %L where id = %L', 'exports/' || :'tb' || '/' || :'ja' || '.zip', :'ja')), 'err=23514%',
  '[D17] a row a worker ran (attempts > 0) cannot carry a key that is not exports/<its tenant>/<its id>.zip: the table says what export_complete says');
-- [D13] the request path can now download it (the whole loop through the database).
select ew_ctx(:'ta', 'staff', :'sa');
:to_app
select storage_key as dl_key, row_count as dl_rows from export_download_open(:'ta'::uuid, :'ja'::uuid, 5) \gset
:to_priv
select ew_text(:'dl_key', :'key_a', '[D13] export_download_open (the request path) hands out exactly the key the worker completed');
select ew_eq(:'dl_rows'::bigint, 8, '[D14] with the row count');
-- A complete job is no longer claimable and its holder cannot read on.
select ew_ctx(:'ta', '');
:to_scanner
select ew_eq((select count(*) from export_claim(:'ta'::uuid, 120)), 0, '[D15] a complete job is not claimable');
select ew_run(format('select * from export_businesses_page(%L::uuid, %L::uuid, 3)', :'ta', :'ja')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[D16] and a page read on it is refused');
:to_priv

-- [X] fail and attempts_exhausted. Tenant A is free again (its job is complete), so a new request makes a new job.
select ew_ctx(:'ta', 'staff', :'sa');
:to_app
select job_id::text as jx from export_request(:'ta'::uuid, 'full', 'csv', 1000) \gset
:to_priv
select ew_true(:'jx' <> :'ja', '[X1] after a completed export the tenant can request another: a new job');
select ew_ctx(:'ta', '');
:to_scanner
select attempt as ax from export_claim(:'ta'::uuid, 120) \gset
select ew_run(format('select export_fail(%L::uuid, %L::uuid, %s, %L)', :'ta', :'jx', :'ax', 'attempts_exhausted')) as r \gset
select ew_text(:'r', 'err=22023: export_bad_code', '[X2] a worker cannot name a code that is the database''s own (attempts_exhausted, abandoned, legacy)');
select ew_run(format('select export_fail(%L::uuid, %L::uuid, %s, %L)', :'ta', :'jx', :'ax' + 1, 'internal')) as r \gset
select ew_text(:'r', 'err=22023: export_lease_lost', '[X3] a wrong attempt cannot fail the job');
select export_fail(:'ta'::uuid, :'jx'::uuid, :'ax'::integer, 'storage_error') as x_first \gset
select ew_val(format('select export_fail(%L::uuid, %L::uuid, %s, %L)', :'ta', :'jx', :'ax', 'storage_error')) as x_second \gset
:to_priv
select ew_text(:'x_first', 'failed', '[X4] the holder fails the job with a code');
select ew_true((select j.status = 'failed' and j.failure_code = 'storage_error' and j.lease_until is null and j.storage_key is null from export_job j where j.id = :'jx'::uuid), '[X5] the row says failed / storage_error, no lease, no key');
select ew_text(:'x_second', 'already_failed', '[X6] repeated: already_failed, and nothing changes');
select ew_eq((select count(*) from audit_event where entity_id = :'jx'::uuid and action = 'export.failed' and (after->>'failure_code') = 'storage_error'), 1, '[X7] audited once with the code');
-- three attempts, then attempts_exhausted.
select ew_ctx(:'ta', 'staff', :'sa');
:to_app
select job_id::text as jy from export_request(:'ta'::uuid, 'full', 'csv', 1000) \gset
:to_priv
select ew_ctx(:'ta', '');
:to_scanner
select count(*) as y1 from export_claim(:'ta'::uuid, 10) \gset
:to_priv
update export_job set lease_until = now() - interval '1 second' where id = :'jy'::uuid;
:to_scanner
select count(*) as y2 from export_claim(:'ta'::uuid, 10) \gset
:to_priv
update export_job set lease_until = now() - interval '1 second' where id = :'jy'::uuid;
:to_scanner
select count(*) as y3 from export_claim(:'ta'::uuid, 10) \gset
:to_priv
update export_job set lease_until = now() - interval '1 second' where id = :'jy'::uuid;
:to_scanner
select count(*) as y4 from export_claim(:'ta'::uuid, 10) \gset
:to_priv
select ew_true(:'y1'::int = 1 and :'y2'::int = 1 and :'y3'::int = 1 and :'y4'::int = 0, '[C12] a job is claimed three times (a crashed worker is retried twice) and the fourth claim gives nothing');
select ew_true((select j.status = 'failed' and j.failure_code = 'attempts_exhausted' and j.attempts = 3 and j.lease_until is not null and j.lease_until <= now() from export_job j where j.id = :'jy'::uuid),
  '[C13] and the job is failed / attempts_exhausted after three attempts, and it KEEPS the end of its last lease (W5.5: the retention grace of the failed arm counts from it)');
select ew_eq((select count(*) from audit_event where entity_id = :'jy'::uuid and action = 'export.failed' and (after->>'failure_code') = 'attempts_exhausted'), 1, '[C14] audited once');
select ew_eq((select count(*) from audit_event where entity_id = :'jy'::uuid and action = 'export.started'), 3, '[C15] with three export.started rows before it');

-- [L2] SYSTEM FAILURES DO NOT USE UP THE CAP (W5.2 round 1, database 3). Tenant C, a cap of 3 new exports per 24 hours: three exports that fail with storage_error (the
-- store is down, not the admin's doing) leave the tenant able to ask a fourth time. A failed job the system caused is not "an export made".
select ew_ctx(:'tc', 'staff', :'sc');
:to_app
select job_id::text as lc1 from export_request(:'tc'::uuid, 'full', 'csv', 3) \gset
:to_priv
select ew_ctx(:'tc', '');
:to_scanner
select attempt as lca1 from export_claim(:'tc'::uuid, 60) \gset
select export_fail(:'tc'::uuid, :'lc1'::uuid, :'lca1'::integer, 'storage_error') as lcf1 \gset
:to_priv
select ew_ctx(:'tc', 'staff', :'sc');
:to_app
select job_id::text as lc2 from export_request(:'tc'::uuid, 'full', 'csv', 3) \gset
:to_priv
select ew_ctx(:'tc', '');
:to_scanner
select attempt as lca2 from export_claim(:'tc'::uuid, 60) \gset
select export_fail(:'tc'::uuid, :'lc2'::uuid, :'lca2'::integer, 'source_error') as lcf2 \gset
:to_priv
select ew_ctx(:'tc', 'staff', :'sc');
:to_app
select job_id::text as lc3 from export_request(:'tc'::uuid, 'full', 'csv', 3) \gset
:to_priv
select ew_ctx(:'tc', '');
:to_scanner
select attempt as lca3 from export_claim(:'tc'::uuid, 60) \gset
select export_fail(:'tc'::uuid, :'lc3'::uuid, :'lca3'::integer, 'storage_error') as lcf3 \gset
:to_priv
select ew_eq((select count(*) from export_job where tenant_id = :'tc'::uuid and status = 'failed' and failure_code in ('storage_error', 'source_error')), 3,
  '[L2a] three exports failed for system reasons inside the 24 hours');
select ew_ctx(:'tc', 'staff', :'sc');
:to_app
select ew_run(format('select * from export_request(%L::uuid, ''full'', ''csv'', 3)', :'tc')) as r \gset
:to_priv
select ew_text(:'r', 'ok', '[L2b] and the tenant can still ask: system failures do not count against the cap of 3 (a completed export would)');

-- [L2c] an export the system abandoned AFTER a worker had claimed it (a crash: attempts > 0) does not count either. Tenant D, a cap of 1: request, claim, let the lease run
-- out; the next request abandons that job (012's rule) and, with the cap at 1, is still allowed. (A job abandoned without ever being claimed still counts: 012's X18.)
select ew_ctx(:'td', 'staff', :'sd');
:to_app
select job_id::text as ld1 from export_request(:'td'::uuid, 'full', 'csv', 1) \gset
:to_priv
select ew_ctx(:'td', '');
:to_scanner
select attempt as lda1 from export_claim(:'td'::uuid, 60) \gset
:to_priv
update export_job set lease_until = now() - interval '1 second' where id = :'ld1'::uuid;
select ew_ctx(:'td', 'staff', :'sd');
:to_app
select ew_run(format('select * from export_request(%L::uuid, ''full'', ''csv'', 1)', :'td')) as r \gset
:to_priv
select ew_text(:'r', 'ok', '[L2c] a job abandoned after it was claimed (attempts > 0) does not use up the cap of 1');
select ew_true((select j.status = 'failed' and j.failure_code = 'abandoned' and j.attempts = 1 from export_job j where j.id = :'ld1'::uuid), '[L2d] and it was abandoned by that request, having run one attempt');

-- ================================================================ cleanup
delete from audit_event where tenant_id in (:'ta'::uuid, :'tb'::uuid, :'tc'::uuid, :'td'::uuid);
delete from tenant where slug like :'slug' || '-%';
select ew_eq((select count(*) from tenant where slug like 'ew-%'), 0, '[Z1] the suite removed everything it seeded');
