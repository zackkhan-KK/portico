-- Proves 008: every security-definer function is owned by the NOLOGIN, non-superuser,
-- non-bypassrls role portico_definer, is pinned to a safe search_path, STILL WORKS, and
-- that the role's own policies are real walls rather than decoration.
--
-- Before 008 the definer functions worked only because the migration role that owns
-- them is a superuser and so bypasses FORCE ROW LEVEL SECURITY. Changing the owner
-- subjects them to RLS. A function that then silently returns zero rows, or updates
-- zero rows, does not raise: login simply fails closed while every structural check
-- stays green. So the F section calls each re-owned function against real fixture rows,
-- as the login role that may execute it since 010 (portico_app for the request path,
-- portico_auth for sign-in and claim; resolve_session, which neither may execute, as the
-- definer), and asserts the EFFECT (rows returned, rows written, audit rows present), not
-- merely that the call did not error. The A section then acts as portico_definer itself,
-- with tenant A in the session, and proves it reads, inserts and updates nothing that
-- belongs to tenant B, and writes a 'staff' audit row only as the staff actor the
-- context names (010 relaxed 008's blanket refusal to exactly that).
--
-- Self-seeding: its own tenants under a unique slug (stale ones from an aborted run are
-- removed first), ids captured as the privileged role before `set role`. The helpers
-- live in pg_temp, so they vanish with the session and this file neither drops nor
-- leaves anything behind except through the final tenant delete (which cascades). They
-- are only ever called as the privileged role, never under `set role`.
--
-- ADDING A SECURITY-DEFINER FUNCTION: add its signature to the expected list in [S1] and
-- exercise it in the F section as portico_app. S1 fails until the first is done, review
-- should not pass without the second.
\set ON_ERROR_STOP on

create or replace function pg_temp.s008_assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function pg_temp.s008_assert_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

-- Stale fixture from an aborted earlier run (privileged; cascades to every child row).
delete from tenant where slug like 's008-%';

-- ===========================================================================
-- Structure (privileged role)
-- ===========================================================================

-- [S1b] Every one of them is owned by portico_definer.
select pg_temp.s008_assert_true(
  not exists (select 1 from pg_proc p join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'public' and p.prosecdef and pg_get_userbyid(p.proowner) <> 'portico_definer'),
  '[S1b] every security definer function is owned by portico_definer; not yet: '
  || coalesce((select string_agg(p.proname || ' (' || pg_get_userbyid(p.proowner) || ')', ', ' order by p.proname)
               from pg_proc p join pg_namespace n on n.oid = p.pronamespace
               where n.nspname = 'public' and p.prosecdef and pg_get_userbyid(p.proowner) <> 'portico_definer'), 'none'));

-- [S1] The security-definer functions in the public schema are EXACTLY these forty-six (thirteen from 008, eleven from 010, nine from 011, two from 012, eleven from 013):
-- a set equality, so a new definer function fails here until it is listed (and then
-- exercised below), and a listed one that disappears fails too.
with expected(fn) as (
  select unnest(array[
    'resolve_tenant(text)',
    'get_active_form(uuid,text)',
    'list_active_forms(uuid)',
    'issue_upload_intent(uuid,text,bigint,text,text,text)',
    'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)',
    'claim_business(uuid,text)',
    'resolve_staff_login(uuid,citext)',
    'resolve_business_login(uuid,citext)',
    'resolve_session(uuid,text)',
    'record_login_attempt(uuid,text,citext,boolean,inet)',
    'record_auth_event(uuid,text,citext,inet,jsonb)',
    'begin_staff_login(uuid,citext)',
    'record_staff_login_failure(uuid,uuid)',
    -- 011
    'list_tenant_ids()',
    'list_unconsumed_upload_keys(uuid,interval)',
    'delete_unconsumed_upload_keys(uuid,text[],interval)',
    'known_storage_keys(uuid,text[])',
    'list_pending_documents(uuid,timestamp with time zone,uuid)',
    'delete_own_unconsumed_upload_keys(uuid,text[])',
    'set_document_scan_status(uuid,text,text)',
    'record_upload_refusal(uuid,text,text)',
    'list_tenants_with_pending()',
    -- 010 (exercised in db/tests/sessions_010_test.sql)
    'session_create(uuid,text,inet,text,text)',
    'session_validate(uuid,text)',
    'session_revoke(uuid,text)',
    'session_revoke_all(uuid,text)',
    'invalidate_claim_tokens_on_email_change()',
    'begin_business_login(uuid,citext)',
    'record_business_login_failure(uuid,uuid)',
    'token_issue(uuid,text,text,uuid,citext)',
    'token_consume(uuid,text,text,boolean)',
    'register_business_account(uuid,text,text)',
    'record_app_auth_event(uuid,text,citext,inet,jsonb)',
    -- 012 (exercised in db/tests/export_job_test.sql)
    'export_request(uuid,text,text,integer)',
    'export_download_open(uuid,uuid,integer)',
    -- 013 (the export worker; exercised in db/tests/export_worker_013_test.sql)
    'export_tenants_with_work()',
    'export_claim(uuid,integer)',
    'export_renew_lease(uuid,uuid,integer,integer)',
    'export_businesses_page(uuid,uuid,integer,uuid,integer)',
    'export_submissions_page(uuid,uuid,integer,uuid,integer)',
    'export_complete(uuid,uuid,integer,text,bigint)',
    'export_fail(uuid,uuid,integer,text)',
    -- 013, export retention (exercised in db/tests/export_retention_013_test.sql)
    'export_purge_candidates(uuid,integer,uuid)',
    'export_purge_mark(uuid,uuid,boolean)',
    'export_part_purgeable(uuid,text[])',
    'export_purge_tenants()'])
), actual(fn) as (
  select p.oid::regprocedure::text
  from pg_proc p join pg_namespace n on n.oid = p.pronamespace
  where n.nspname = 'public' and p.prosecdef
)
select coalesce(string_agg(x.fn || ' ' || x.side, ', ' order by x.fn), 'none') as s1_diff
from (
  select fn, 'is security definer but not expected' as side from actual where fn not in (select fn from expected)
  union all
  select fn, 'is expected but not security definer' from expected where fn not in (select fn from actual)
) x \gset
select pg_temp.s008_assert_true(:'s1_diff' = 'none',
  '[S1a] the security definer functions are exactly the forty-six expected (thirteen from 008, eleven from 010, nine from 011, two from 012, eleven from 013); differences: ' || :'s1_diff');

-- [S1c] The three-argument claim_business, which let the caller choose whose account is
-- bound (004), no longer exists in any form.
select pg_temp.s008_assert_true(
  to_regprocedure('claim_business(uuid,text,uuid)') is null
  and to_regprocedure('claim_business(uuid,text)') is not null,
  '[S1c] claim_business(uuid,text,uuid) is gone; only claim_business(uuid,text) remains');

-- [S2] The role exists, cannot log in, is not a superuser and does not bypass RLS.
select pg_temp.s008_assert_true(
  coalesce((select not rolsuper and not rolbypassrls and not rolcanlogin and not rolcreaterole and not rolcreatedb
            from pg_roles where rolname = 'portico_definer'), false),
  '[S2] portico_definer exists as NOLOGIN, not superuser, not bypassrls');

-- [S3] Every definer function pins search_path, with pg_temp last.
select pg_temp.s008_assert_true(
  not exists (select 1 from pg_proc p join pg_namespace n on n.oid = p.pronamespace
              where n.nspname = 'public' and p.prosecdef
                and not coalesce('search_path=pg_catalog, public, pg_temp' = any (p.proconfig), false)),
  '[S3] every security definer function has search_path = pg_catalog, public, pg_temp; missing: '
  || coalesce((select string_agg(p.proname, ', ' order by p.proname)
               from pg_proc p join pg_namespace n on n.oid = p.pronamespace
               where n.nspname = 'public' and p.prosecdef
                 and not coalesce('search_path=pg_catalog, public, pg_temp' = any (p.proconfig), false)), 'none'));

-- [S4] The application role is not a member of the definer role, directly or indirectly.
select pg_temp.s008_assert_true(
  exists (select 1 from pg_roles where rolname = 'portico_definer')
  and not pg_has_role('portico_app', 'portico_definer', 'member')
  and not exists (select 1 from pg_auth_members m
                  where m.roleid = (select oid from pg_roles where rolname = 'portico_definer')
                    and m.member = (select oid from pg_roles where rolname = 'portico_app')),
  '[S4] portico_app is not a member of portico_definer');

-- [S4b] The definer is a member of NO role (it would inherit that role's privileges), and nobody
-- but a superuser can create objects in public.
select pg_temp.s008_assert_true(
  not exists (select 1 from pg_auth_members m where m.member = (select oid from pg_roles where rolname = 'portico_definer')),
  '[S4b] portico_definer is a member of no role');
select pg_temp.s008_assert_true(
  not has_schema_privilege('public', 'public', 'create')
  and not has_schema_privilege('portico_app', 'public', 'create')
  and not has_schema_privilege('portico_definer', 'public', 'create'),
  '[S4b] nobody but the owner can create objects in schema public');

-- [S4c] The EXACT set of policies that name only portico_definer: (table, name, command, kind).
-- A stale draft, a permissive policy where a restrictive one is meant, or an extra one, fails here.
select coalesce(string_agg(x.k, ', ' order by x.k), 'none') as s4c_diff
from (
  (select format('%s.%s %s %s', c.relname, pol.polname,
                 case pol.polcmd when 'r' then 'SELECT' when 'a' then 'INSERT' when 'w' then 'UPDATE' when 'd' then 'DELETE' else '*' end,
                 case when pol.polpermissive then 'PERMISSIVE' else 'RESTRICTIVE' end) as k
   from pg_policy pol join pg_class c on c.oid = pol.polrelid join pg_namespace n on n.oid = c.relnamespace
   where n.nspname = 'public'
     and pol.polroles = array[(select oid from pg_roles where rolname = 'portico_definer')]::oid[]
   except
   select e from unnest(array[
     'tenant.definer_select SELECT PERMISSIVE', 'staff_user.definer_select SELECT PERMISSIVE', 'staff_user.definer_update UPDATE PERMISSIVE',
     'business_account.definer_select SELECT PERMISSIVE', 'business.definer_select SELECT PERMISSIVE', 'business.definer_insert INSERT PERMISSIVE',
     'business.definer_update UPDATE PERMISSIVE', 'claim_token.definer_select SELECT PERMISSIVE', 'claim_token.definer_update UPDATE PERMISSIVE',
     'form_definition.definer_select SELECT PERMISSIVE', 'submission.definer_select SELECT PERMISSIVE', 'submission.definer_insert INSERT PERMISSIVE',
     'submission_document.definer_insert INSERT PERMISSIVE', 'submission_document.definer_select SELECT PERMISSIVE', 'submission_document.definer_update UPDATE PERMISSIVE', 'upload_intent.definer_select SELECT PERMISSIVE', 'upload_intent.definer_insert INSERT PERMISSIVE', 'upload_intent.definer_delete DELETE PERMISSIVE',
     'upload_intent.definer_update UPDATE PERMISSIVE', 'app_session.definer_select SELECT PERMISSIVE', 'login_attempt.definer_select SELECT PERMISSIVE',
     'login_attempt.definer_insert INSERT PERMISSIVE', 'audit_event.definer_insert INSERT PERMISSIVE',
     'audit_event.definer_insert_actor_type INSERT RESTRICTIVE', 'business.definer_insert_account_in_tenant INSERT RESTRICTIVE',
     'business.definer_update_account_in_tenant UPDATE RESTRICTIVE', 'app_session.definer_insert INSERT PERMISSIVE', 'app_session.definer_update UPDATE PERMISSIVE', 'business_account.definer_insert INSERT PERMISSIVE', 'business_account.definer_update UPDATE PERMISSIVE', 'claim_token.definer_insert INSERT PERMISSIVE', 'auth_token.definer_select SELECT PERMISSIVE', 'auth_token.definer_insert INSERT PERMISSIVE', 'auth_token.definer_update UPDATE PERMISSIVE', 'export_job.definer_select SELECT PERMISSIVE', 'export_job.definer_update UPDATE PERMISSIVE']) as e)
  union all
  (select 'MISSING ' || e from unnest(array[
     'tenant.definer_select SELECT PERMISSIVE', 'staff_user.definer_select SELECT PERMISSIVE', 'staff_user.definer_update UPDATE PERMISSIVE',
     'business_account.definer_select SELECT PERMISSIVE', 'business.definer_select SELECT PERMISSIVE', 'business.definer_insert INSERT PERMISSIVE',
     'business.definer_update UPDATE PERMISSIVE', 'claim_token.definer_select SELECT PERMISSIVE', 'claim_token.definer_update UPDATE PERMISSIVE',
     'form_definition.definer_select SELECT PERMISSIVE', 'submission.definer_select SELECT PERMISSIVE', 'submission.definer_insert INSERT PERMISSIVE',
     'submission_document.definer_insert INSERT PERMISSIVE', 'submission_document.definer_select SELECT PERMISSIVE', 'submission_document.definer_update UPDATE PERMISSIVE', 'upload_intent.definer_select SELECT PERMISSIVE', 'upload_intent.definer_insert INSERT PERMISSIVE', 'upload_intent.definer_delete DELETE PERMISSIVE',
     'upload_intent.definer_update UPDATE PERMISSIVE', 'app_session.definer_select SELECT PERMISSIVE', 'login_attempt.definer_select SELECT PERMISSIVE',
     'login_attempt.definer_insert INSERT PERMISSIVE', 'audit_event.definer_insert INSERT PERMISSIVE',
     'audit_event.definer_insert_actor_type INSERT RESTRICTIVE', 'business.definer_insert_account_in_tenant INSERT RESTRICTIVE',
     'business.definer_update_account_in_tenant UPDATE RESTRICTIVE', 'app_session.definer_insert INSERT PERMISSIVE', 'app_session.definer_update UPDATE PERMISSIVE', 'business_account.definer_insert INSERT PERMISSIVE', 'business_account.definer_update UPDATE PERMISSIVE', 'claim_token.definer_insert INSERT PERMISSIVE', 'auth_token.definer_select SELECT PERMISSIVE', 'auth_token.definer_insert INSERT PERMISSIVE', 'auth_token.definer_update UPDATE PERMISSIVE', 'export_job.definer_select SELECT PERMISSIVE', 'export_job.definer_update UPDATE PERMISSIVE']) as e
   where e not in (
     select format('%s.%s %s %s', c.relname, pol.polname,
                 case pol.polcmd when 'r' then 'SELECT' when 'a' then 'INSERT' when 'w' then 'UPDATE' when 'd' then 'DELETE' else '*' end,
                 case when pol.polpermissive then 'PERMISSIVE' else 'RESTRICTIVE' end)
     from pg_policy pol join pg_class c on c.oid = pol.polrelid join pg_namespace n on n.oid = c.relnamespace
     where n.nspname = 'public' and pol.polroles = array[(select oid from pg_roles where rolname = 'portico_definer')]::oid[]))
) x \gset
select pg_temp.s008_assert_true(:'s4c_diff' = 'none',
  '[S4c] the definer policies are exactly the 36 expected (table, name, command, kind); differences: ' || :'s4c_diff');

-- [S5] The definer role's privileges are EXACTLY the intended matrix. Table level
-- first (select, insert), over every table in public so a new table with an
-- accidental grant, or a missing one, shows up.
select coalesce(string_agg(have.relname || ' (select ' || have.sel || ', insert ' || have.ins || ')', ', ' order by have.relname), 'none') as s5_tables
from (select c.relname,
             has_table_privilege('portico_definer', c.oid, 'select') as sel,
             has_table_privilege('portico_definer', c.oid, 'insert') as ins
      from pg_class c join pg_namespace n on n.oid = c.relnamespace
      where n.nspname = 'public' and c.relkind = 'r') have
left join (values
    ('staff_user',          true,  false),
    ('business_account',    true,  true),
    ('business',            true,  true),
    ('claim_token',         true,  true),
    ('form_definition',     true,  false),
    ('submission',          true,  true),
    ('submission_document', true,  true),
    ('upload_intent',       true,  true),
    ('app_session',         true,  true),
    ('auth_token',          true,  true),
    ('login_attempt',       true,  true),
    ('audit_event',         false, true)
    -- export_job (012): the definer holds COLUMN-level rights only (no table-level select or insert), so it has no row here
  ) as want(relname, sel, ins) on want.relname = have.relname
where have.sel is distinct from coalesce(want.sel, false)
   or have.ins is distinct from coalesce(want.ins, false) \gset s5a_
select pg_temp.s008_assert_true(:'s5a_s5_tables' = 'none',
  '[S5] table-level SELECT and INSERT match the matrix exactly; mismatches: ' || :'s5a_s5_tables');

-- No table-level UPDATE, and nowhere DELETE, TRUNCATE, REFERENCES or TRIGGER.
select coalesce(string_agg(c.relname, ', ' order by c.relname), 'none') as s5_bad
from pg_class c join pg_namespace n on n.oid = c.relnamespace
where n.nspname = 'public' and c.relkind = 'r'
  and (has_table_privilege('portico_definer', c.oid, 'update')
    or (has_table_privilege('portico_definer', c.oid, 'delete') and c.relname <> 'upload_intent')   -- 011: the sweep
    or has_table_privilege('portico_definer', c.oid, 'truncate')
    or has_table_privilege('portico_definer', c.oid, 'references')
    or has_table_privilege('portico_definer', c.oid, 'trigger')) \gset s5b_
select pg_temp.s008_assert_true(:'s5b_s5_bad' = 'none',
  '[S5] no table-level UPDATE, and no DELETE, TRUNCATE, REFERENCES or TRIGGER anywhere; found on: ' || :'s5b_s5_bad');

-- UPDATE is column level and exactly these columns.
select coalesce(string_agg(c.relname || '.' || a.attname, ', ' order by c.relname, a.attname), 'none') as s5_upd
from pg_attribute a join pg_class c on c.oid = a.attrelid join pg_namespace n on n.oid = c.relnamespace
where n.nspname = 'public' and c.relkind = 'r' and a.attnum > 0 and not a.attisdropped
  and has_column_privilege('portico_definer', c.oid, a.attnum, 'update') \gset s5c_
select pg_temp.s008_assert_true(
  :'s5c_s5_upd' = 'app_session.last_seen_at, app_session.revoked_at, auth_token.consumed_at, business.account_id, business_account.email_verified_at, business_account.failed_logins, business_account.last_login_at, business_account.locked_until, business_account.status, claim_token.consumed_at, export_job.attempts, export_job.completed_at, export_job.failure_code, export_job.lease_until, export_job.opens, export_job.purged_at, export_job.row_count, export_job.status, export_job.storage_key, staff_user.failed_logins, staff_user.last_login_at, staff_user.locked_until, submission_document.scan_status, upload_intent.consumed_at',
  '[S5] column-level UPDATE is exactly the twenty-four columns listed in the check above (five from 008, nine from 010, one from 011, three from 012, six from 013); got: ' || :'s5c_s5_upd');

-- SELECT on tenant is column level: id, slug, name, branding and nothing else.
select coalesce(string_agg(a.attname, ', ' order by a.attname), 'none') as s5_ten
from pg_attribute a
where a.attrelid = 'tenant'::regclass and a.attnum > 0 and not a.attisdropped
  and has_column_privilege('portico_definer', a.attrelid, a.attnum, 'select') \gset s5d_
select pg_temp.s008_assert_true(:'s5d_s5_ten' = 'branding, id, name, slug',
  '[S5] SELECT on tenant is exactly (id, slug, name, branding); got: ' || :'s5d_s5_ten');

-- The two named worst cases, stated plainly.
select pg_temp.s008_assert_true(
  not has_column_privilege('portico_definer', 'staff_user', 'password_hash', 'update')
  and not has_column_privilege('portico_definer', 'staff_user', 'mfa_secret', 'update')
  and not has_table_privilege('portico_definer', 'audit_event', 'select')
  and not has_column_privilege('portico_definer', 'audit_event', 'id', 'select')
  and not has_column_privilege('portico_definer', 'audit_event', 'after', 'update'),
  '[S5] no UPDATE on staff_user credentials, and no SELECT or UPDATE on audit_event');

-- [S6] The columns W1 needs exist, with the right types.
select pg_temp.s008_assert_true(
  (select count(*) from information_schema.columns
   where table_schema = 'public'
     and ((table_name, column_name, data_type) in (
            ('staff_user', 'mfa_last_used_step', 'bigint'),
            ('staff_user', 'password_changed_at', 'timestamp with time zone'),
            ('business_account', 'password_changed_at', 'timestamp with time zone')))) = 3,
  '[S6] mfa_last_used_step and both password_changed_at columns exist');

-- [S7] begin_staff_login waits at most 3 s for the advisory lock.
select pg_temp.s008_assert_true(
  exists (select 1 from pg_proc
          where oid = 'begin_staff_login(uuid,citext)'::regprocedure
            and 'lock_timeout=3s' = any (proconfig)),
  '[S7] begin_staff_login has lock_timeout=3s');

-- [S8] Nobody can create temporary objects in this database (pg_temp shadowing).
select pg_temp.s008_assert_true(
  not has_database_privilege('portico_app', current_database(), 'temp')
  and not has_database_privilege('portico_definer', current_database(), 'temp'),
  '[S8] TEMP on the database is revoked from public');

-- [S10] The helpers the definer functions call carry an EXPLICIT execute grant to the
-- definer role, so a later `revoke ... from public` cannot silently break them.
select pg_temp.s008_assert_eq(
  (select count(*) from unnest(array[
     'app_tenant()', 'app_actor_type()', 'app_account()', 'assert_session_tenant(uuid)',
     'next_reference(uuid)', 'digest(text,text)', 'app_staff()']) as f
   where exists (select 1 from pg_proc p cross join lateral aclexplode(p.proacl) a
                 where p.oid = to_regprocedure(f)
                   and a.grantee = (select oid from pg_roles where rolname = 'portico_definer')
                   and a.privilege_type = 'EXECUTE')),
  6 + (case when to_regprocedure('app_staff()') is not null then 1 else 0 end),
  '[S10] portico_definer has an explicit EXECUTE grant on every helper function (six from 008, app_staff from 010)');

-- ===========================================================================
-- Fixture (privileged role). Two tenants. Every lookup is scoped to a tenant created
-- here; tokens and keys carry the unique slug.
-- ===========================================================================
select 's008-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'S008 A'), (:'slug' || '-b', 'S008 B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset

insert into staff_user (tenant_id, email, password_hash, display_name, role)
values (:'ta'::uuid, 'login@s008.test', 'HASH-login@s008.test', 'S', 'staff_admin'),
       (:'ta'::uuid, 'lock@s008.test',  'HASH', 'S', 'staff_admin'),
       (:'ta'::uuid, 'nine@s008.test',  'HASH', 'S', 'staff_admin'),
       (:'tb'::uuid, 'victim@s008.test', 'HASH', 'S', 'staff_admin');

insert into business_account (tenant_id, email, password_hash, status, email_verified_at)
values (:'ta'::uuid, 'acct@s008.test',    'ACCTHASH', 'active',    now()),
       (:'ta'::uuid, 'acct2@s008.test',   'ACCTHASH', 'active',    now()),
       (:'ta'::uuid, 'acctunv@s008.test', 'ACCTHASH', 'active',    null),
       (:'ta'::uuid, 'acctsus@s008.test', 'ACCTHASH', 'suspended', now()),
       (:'tb'::uuid, 'acctb@s008.test',   'ACCTHASH', 'active',    now());

insert into form_definition (tenant_id, key, version, title, schema, is_active)
values (:'ta'::uuid, 'reg008',  1, 'S008 Registration A', '{"fields":[]}'::jsonb, true),
       (:'tb'::uuid, 'regb008', 1, 'S008 Registration B', '{"fields":[]}'::jsonb, true);

insert into business (tenant_id, legal_name, contact_email, source)
values (:'ta'::uuid, 'Claimable 008',    'acct@s008.test',     'migration'),
       (:'tb'::uuid, 'Victim Biz 008',   'victimb@s008.test',  'migration'),
       -- Its contact email is acct2's address ON PURPOSE: the orphan-token case below (tenant A's token pointing at this
       -- tenant B business, recipient acct2) must be refusable ONLY by the tenant guard, never by an address mismatch.
       (:'tb'::uuid, 'Victim Biz 2 008', 'acct2@s008.test', 'migration');

select (select id::text from staff_user      where tenant_id = :'ta'::uuid and email = 'login@s008.test')   as login_id,
       (select id::text from staff_user      where tenant_id = :'ta'::uuid and email = 'lock@s008.test')    as lock_id,
       (select id::text from staff_user      where tenant_id = :'ta'::uuid and email = 'nine@s008.test')    as nine_id,
       (select id::text from staff_user      where tenant_id = :'tb'::uuid and email = 'victim@s008.test')  as victim_id,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'acct@s008.test')   as acct_id,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'acct2@s008.test')  as acct2_id,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'acctunv@s008.test') as acctunv_id,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'acctsus@s008.test') as acctsus_id,
       (select id::text from business_account where tenant_id = :'tb'::uuid and email = 'acctb@s008.test') as acctb_id,
       (select id::text from business         where tenant_id = :'ta'::uuid and legal_name = 'Claimable 008')  as claim_biz_id,
       (select id::text from business         where tenant_id = :'tb'::uuid and legal_name = 'Victim Biz 008') as bizb_id,
       (select id::text from form_definition  where tenant_id = :'ta'::uuid and key = 'reg008')   as fda_id,
       (select id::text from form_definition  where tenant_id = :'tb'::uuid and key = 'regb008')  as fdb_id \gset

insert into claim_token (tenant_id, business_id, token_hash, expires_at)
values (:'ta'::uuid, :'claim_biz_id'::uuid, (md5('tok-a-' || :'slug') || md5('xtok-a-' || :'slug')), now() + interval '1 day'),
       (:'tb'::uuid, :'bizb_id'::uuid,      (md5('tok-b-' || :'slug') || md5('xtok-b-' || :'slug')), now() + interval '1 day');

-- 010 binds a claim token to the email it was issued for: record the recipient (the business's contact email) on
-- the fixture tokens. This suite runs against ALL migrations (S1a below counts the twenty-three functions, ten of
-- them 010's), so the column always exists; there is no 008-only variant of it any more.
update claim_token set recipient_email = (select b.contact_email from business b where b.id = claim_token.business_id)
where recipient_email is null;

insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'ta'::uuid, 'staff', :'login_id'::uuid,  (md5('sess-' || :'slug') || md5('xsess-' || :'slug')), now() + interval '1 hour'),
       (:'tb'::uuid, 'staff', :'victim_id'::uuid, (md5('sess-b-' || :'slug') || md5('xsess-b-' || :'slug')), now() + interval '1 hour');

-- Tenant B rows in every table the definer role can read, so "reads zero of B" is not vacuous.
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at)
values (:'tb'::uuid, 'upl-b-' || :'slug', 'application/pdf', 1000, now() + interval '1 day');
insert into login_attempt (tenant_id, actor_type, email, succeeded)
values (:'tb'::uuid, 'staff', 'victim@s008.test', false);
insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
values (:'tb'::uuid, :'bizb_id'::uuid, :'fdb_id'::uuid, 1, '{}'::jsonb);
select (select id::text from submission where tenant_id = :'tb'::uuid) as subb_id \gset
-- A tenant B business that is BOUND to tenant B's account: an update of it by the definer
-- role (sessioned in tenant A) is observable, because its account_id would change.
insert into business (tenant_id, account_id, legal_name, source)
values (:'tb'::uuid, :'acctb_id'::uuid, 'Bound Biz 008', 'portal');

-- Hand the ids to DO blocks, which cannot see psql variables.
select set_config('t008.acctunv_id', :'acctunv_id', false), set_config('t008.acctsus_id', :'acctsus_id', false);
select set_config('t008.slug', :'slug', false), set_config('t008.ta', :'ta', false),
       set_config('t008.tb', :'tb', false), set_config('t008.login_id', :'login_id', false),
       set_config('t008.acct_id', :'acct_id', false), set_config('t008.acct2_id', :'acct2_id', false),
       set_config('t008.acctb_id', :'acctb_id', false), set_config('t008.claim_biz_id', :'claim_biz_id', false),
       set_config('t008.bizb_id', :'bizb_id', false), set_config('t008.fda_id', :'fda_id', false),
       set_config('t008.fdb_id', :'fdb_id', false), set_config('t008.subb_id', :'subb_id', false);

-- [S9] The auth_token one-actor check exists and behaves: both set is refused,
-- either one alone, or neither (an email-addressed invitation), is accepted.
select pg_temp.s008_assert_eq(
  (select count(*) from pg_constraint
   where conrelid = 'auth_token'::regclass and contype = 'c'
     and pg_get_constraintdef(oid) like '%num_nonnulls(staff_id, account_id) <= 1%'), 1,
  '[S9] auth_token carries the num_nonnulls(staff_id, account_id) <= 1 check');
do $t$ begin
  begin
    insert into auth_token (tenant_id, purpose, staff_id, account_id, token_hash, expires_at)
    values (current_setting('t008.ta')::uuid, 'password_reset',
            current_setting('t008.login_id')::uuid, current_setting('t008.acct_id')::uuid,
            (md5('both-' || current_setting('t008.slug')) || md5('xboth-' || current_setting('t008.slug'))), now() + interval '1 hour');
    raise exception 'FAIL [S9] a token with both staff_id and account_id was accepted';
  exception when check_violation then raise notice 'pass  [S9] a token with both actors is refused';
  end;
  insert into auth_token (tenant_id, purpose, staff_id, token_hash, expires_at)
  values (current_setting('t008.ta')::uuid, 'password_reset', current_setting('t008.login_id')::uuid,
          (md5('staff-' || current_setting('t008.slug')) || md5('xstaff-' || current_setting('t008.slug'))), now() + interval '1 hour');
  insert into auth_token (tenant_id, purpose, account_id, token_hash, expires_at)
  values (current_setting('t008.ta')::uuid, 'password_reset', current_setting('t008.acct_id')::uuid,
          (md5('acct-' || current_setting('t008.slug')) || md5('xacct-' || current_setting('t008.slug'))), now() + interval '1 hour');
  insert into auth_token (tenant_id, purpose, email, token_hash, expires_at)
  values (current_setting('t008.ta')::uuid, 'staff_invitation', 'invitee@s008.test',
          (md5('none-' || current_setting('t008.slug')) || md5('xnone-' || current_setting('t008.slug'))), now() + interval '1 hour');
  raise notice 'pass  [S9] a token with one actor, or none, is accepted';
end $t$;

-- ===========================================================================
-- Function: the application role, in tenant A, with NO authenticated actor
-- (sign-in time). Each result is captured, the role reset, and the EFFECT asserted.
-- ===========================================================================
select set_config('app.tenant_id', :'ta', false);
select set_config('app.actor_type', 'none', false);
select set_config('app.account_id', '', false);

-- [F1] resolve_tenant: runs BEFORE a tenant is known, so with no app.tenant_id at all.
select set_config('app.tenant_id', '', false);
set role portico_app;
select count(*) as n, coalesce(max(id::text), '') as rid, coalesce(max(name), '') as rname
from resolve_tenant(:'slug' || '-a') \gset rt_
select count(*) as n from resolve_tenant(:'slug' || '-nonexistent') \gset rtmiss_
reset role;
select pg_temp.s008_assert_true(:'rt_n' = '1' and :'rt_rid' = :'ta' and :'rt_rname' = 'S008 A',
  '[F1] resolve_tenant returns the tenant for its slug');
select pg_temp.s008_assert_eq(:'rtmiss_n'::bigint, 0, '[F1] resolve_tenant returns nothing for an unknown slug');

-- A direct read of tenant is closed to the application role, with the tenant IN the
-- session (so the zero is the policy, not a missing setting). The staff-actor read is
-- the control: it sees the row, so the zero above is not an empty-table artefact.
select set_config('app.tenant_id', :'ta', false);
set role portico_app;
select count(*) as n from tenant \gset direct_tenant_
select set_config('app.actor_type', 'staff', false);
select count(*) as n from tenant \gset ctl_tenant_
select count(*) as n from staff_user \gset ctl_staff_
select set_config('app.actor_type', 'none', false);
reset role;
select pg_temp.s008_assert_eq(:'direct_tenant_n'::bigint, 0,
  '[F1] portico_app with no actor cannot read tenant directly');
select pg_temp.s008_assert_eq(:'ctl_tenant_n'::bigint, 1,
  '[F1] control: the same read as a staff actor does see the tenant row');

-- [F2] resolve_staff_login: the row for this tenant's email, nothing for another
-- tenant's, and a foreign tenant argument is refused with tenant_mismatch.
set role portico_auth;
select count(*) as n, coalesce(max(id::text), '') as rid, coalesce(max(password_hash), '') as ph
from resolve_staff_login(:'ta'::uuid, 'login@s008.test') \gset rs_
select count(*) as n from resolve_staff_login(:'ta'::uuid, 'victim@s008.test') \gset rsx_
reset role;
set role portico_app;
select count(*) as n from staff_user \gset direct_staff_
reset role;
set role portico_auth;
do $t$ declare msg text; begin
  begin perform resolve_staff_login(gen_random_uuid(), 'login@s008.test');
  exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is distinct from 'tenant_mismatch' then
    raise exception 'FAIL [F2] a foreign tenant: expected tenant_mismatch, got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [F2] resolve_staff_login refuses a foreign tenant with tenant_mismatch';
end $t$;
reset role;
select pg_temp.s008_assert_true(:'rs_n' = '1' and :'rs_rid' = :'login_id' and :'rs_ph' = 'HASH-login@s008.test',
  '[F2] resolve_staff_login returns the staff row');
select pg_temp.s008_assert_eq(:'rsx_n'::bigint, 0, '[F2] resolve_staff_login does not return another tenant''s staff');
select pg_temp.s008_assert_true(:'direct_staff_n' = '0' and :'ctl_staff_n' = '3',
  '[F2] portico_app with no actor cannot read staff_user directly (a staff actor sees its 3)');

-- [F3] resolve_business_login and resolve_session, re-owned alongside the rest.
set role portico_auth;
select count(*) as n, coalesce(max(id::text), '') as rid from resolve_business_login(:'ta'::uuid, 'acct@s008.test') \gset rb_
reset role;
-- resolve_session (005) is executable by no login role since 010 (sessions are validated by session_validate);
-- it is still owned and hardened by the definer, so it is exercised as the definer.
set role portico_definer;
select count(*) as n, coalesce(max(staff_id::text), '') as sid, coalesce(max(staff_role), '') as srole
from resolve_session(:'ta'::uuid, (md5('sess-' || :'slug') || md5('xsess-' || :'slug'))) \gset rn_
reset role;
select pg_temp.s008_assert_true(:'rb_n' = '1' and :'rb_rid' = :'acct_id',
  '[F3] resolve_business_login returns the account');
select pg_temp.s008_assert_true(:'rn_n' = '1' and :'rn_sid' = :'login_id' and :'rn_srole' = 'staff_admin',
  '[F3] resolve_session returns the session joined to its staff user');

-- [F3x] Cross-tenant negatives, as portico_app in tenant A, each for a row that EXISTS in
-- tenant B. The definer functions must return nothing (or raise), not another tenant's data.
set role portico_definer;
select count(*) as n from resolve_session(:'ta'::uuid, (md5('sess-b-' || :'slug') || md5('xsess-b-' || :'slug'))) \gset x1_
reset role;
set role portico_auth;
select count(*) as n from resolve_business_login(:'ta'::uuid, 'acctb@s008.test') \gset x2_
reset role;
set role portico_app;
select count(*) as n from get_active_form(:'ta'::uuid, 'regb008') \gset x3_
select count(*) as n from list_active_forms(:'ta'::uuid) where key = 'regb008' \gset x4_
do $t$ declare msg text; begin
  begin
    perform public_submit(current_setting('t008.ta')::uuid, 'regb008', '{"q":1}'::jsonb,
                          '{"legal_name":"Cross Tenant Co 008"}'::jsonb, null, 'x5-' || current_setting('t008.slug'));
  exception when sqlstate '22023' then msg := sqlerrm; end;
  if msg is distinct from 'form_not_found' then
    raise exception 'FAIL [F3x] public_submit of tenant B''s form key in tenant A: expected form_not_found, got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [F3x] public_submit refuses tenant B''s form key with form_not_found';
end $t$;
reset role;
select pg_temp.s008_assert_eq(:'x1_n'::bigint, 0, '[F3x] resolve_session does not return tenant B''s session');
select pg_temp.s008_assert_eq(:'x2_n'::bigint, 0, '[F3x] resolve_business_login does not return tenant B''s account');
select pg_temp.s008_assert_eq(:'x3_n'::bigint, 0, '[F3x] get_active_form does not return tenant B''s form');
select pg_temp.s008_assert_eq(:'x4_n'::bigint, 0, '[F3x] list_active_forms does not list tenant B''s form');
select pg_temp.s008_assert_eq((select count(*) from business where tenant_id = :'ta'::uuid and legal_name = 'Cross Tenant Co 008'), 0,
  '[F3x] the refused cross-tenant submission created nothing');

-- [F4] record_login_attempt writes the row (incl. its sequence) and counts failures.
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'login@s008.test', false, null) as c1 \gset
select record_login_attempt(:'ta'::uuid, 'staff', 'login@s008.test', false, '10.8.0.1') as c2 \gset
reset role;
select pg_temp.s008_assert_true(:'c1' = '1' and :'c2' = '2',
  '[F4] record_login_attempt returns the running failure count');
select pg_temp.s008_assert_eq((select count(*) from login_attempt
                               where tenant_id = :'ta'::uuid and email = 'login@s008.test' and not succeeded), 2,
  '[F4] record_login_attempt persisted both rows');

-- [F5] record_auth_event writes a system audit row with a hashed email, and refuses
-- an action outside its closed list.
set role portico_auth;
select record_auth_event(:'ta'::uuid, 'auth.login_failed', 'Login@S008.test', '10.8.0.2', '{"reason":"bad_password"}');
do $t$ declare msg text; begin
  begin perform record_auth_event(current_setting('t008.ta')::uuid, 'auth.not_on_the_list', null, null, null);
  exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is distinct from 'auth_action_not_allowed: auth.not_on_the_list' then
    raise exception 'FAIL [F5] an unlisted action: got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [F5] record_auth_event refuses an unlisted action with auth_action_not_allowed';
end $t$;
reset role;
select pg_temp.s008_assert_true(
  (select count(*) = 1
          and bool_and(actor_type = 'system')
          and bool_and(after->>'reason' = 'bad_password')
          and bool_and(after->>'email_hash' = encode(digest('login@s008.test', 'sha256'), 'hex'))
          and bool_and(not (after::text like '%s008.test%'))
   from audit_event where tenant_id = :'ta'::uuid and action = 'auth.login_failed'),
  '[F5] record_auth_event wrote one system audit row with a hashed, lowercased email and no raw address');

-- [F6] record_staff_login_failure persists a lock: failed_logins 9, ten failures in the window.
update staff_user set failed_logins = 9 where id = :'lock_id'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'lock@s008.test', false, null) from generate_series(1, 10);
select record_staff_login_failure(:'ta'::uuid, :'lock_id'::uuid) as lock_result \gset
reset role;
select pg_temp.s008_assert_true(
  (select locked_until > now() + interval '14 minutes' and failed_logins = 10
   from staff_user where id = :'lock_id'::uuid)
  and :'lock_result'::timestamptz = (select locked_until from staff_user where id = :'lock_id'::uuid),
  '[F6] record_staff_login_failure locks the account and returns the persisted time');

-- [F7] The count side, from both sides. failed_logins is already 10, so the
-- consecutive-failure condition is met; only the window count decides. With 9
-- failures in the window it must NOT lock, even though failed_logins reaches 11.
update staff_user set failed_logins = 10 where id = :'nine_id'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'nine@s008.test', false, null) from generate_series(1, 9);
select coalesce(record_staff_login_failure(:'ta'::uuid, :'nine_id'::uuid)::text, 'none') as nine_result \gset
reset role;
select pg_temp.s008_assert_true(
  :'nine_result' = 'none'
  and (select locked_until is null and failed_logins = 11 from staff_user where id = :'nine_id'::uuid),
  '[F7] failed_logins 10 with only 9 window failures does not lock');
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'nine@s008.test', false, null);
select record_staff_login_failure(:'ta'::uuid, :'nine_id'::uuid);
reset role;
select pg_temp.s008_assert_true(
  (select locked_until > now() + interval '14 minutes' and failed_logins = 12
   from staff_user where id = :'nine_id'::uuid),
  '[F7] the tenth window failure, with failed_logins past 10, locks');

-- [F7b] A staff id from another tenant does nothing.
set role portico_auth;
select coalesce(record_staff_login_failure(:'ta'::uuid, :'victim_id'::uuid)::text, 'none') as victim_result \gset
reset role;
select pg_temp.s008_assert_true(
  :'victim_result' = 'none'
  and (select failed_logins = 0 and locked_until is null from staff_user where id = :'victim_id'::uuid),
  '[F7b] another tenant''s staff row is untouched');

-- [F8] begin_staff_login holds an advisory lock until the transaction ends, and
-- refuses a foreign tenant.
set role portico_auth;
do $t$ declare msg text; begin
  begin perform begin_staff_login(gen_random_uuid(), 'login@s008.test');
  exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is distinct from 'tenant_mismatch' then
    raise exception 'FAIL [F8] a foreign tenant: expected tenant_mismatch, got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [F8] begin_staff_login refuses a foreign tenant with tenant_mismatch';
end $t$;
begin;
select begin_staff_login(:'ta'::uuid, 'login@s008.test');
select count(*) as held from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() \gset
commit;
select count(*) as after_commit from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() \gset
reset role;
select pg_temp.s008_assert_eq(:'held'::bigint, 1, '[F8] begin_staff_login holds an advisory lock for the transaction');
select pg_temp.s008_assert_eq(:'after_commit'::bigint, 0, '[F8] the lock is released when the transaction ends');

-- [F9] get_active_form, list_active_forms, issue_upload_intent.
set role portico_app;
select count(*) as n, coalesce(max(key), '') as k from get_active_form(:'ta'::uuid, 'reg008') \gset gf_
select count(*) as n from list_active_forms(:'ta'::uuid) \gset lf_
select count(*) as n, coalesce(max(storage_key), '') as skey
from issue_upload_intent(:'ta'::uuid, 'application/pdf', 1000, 'iphash008') \gset ui_
reset role;
select pg_temp.s008_assert_true(:'gf_n' = '1' and :'gf_k' = 'reg008', '[F9] get_active_form returns the active form');
select pg_temp.s008_assert_eq(:'lf_n'::bigint, 1, '[F9] list_active_forms lists it, and not tenant B''s');
select pg_temp.s008_assert_true(:'ui_n' = '1' and :'ui_skey' <> ''
                                and exists (select 1 from upload_intent
                                            where tenant_id = :'ta'::uuid and storage_key = :'ui_skey'
                                              and consumed_at is null),
  '[F9] issue_upload_intent persisted an unconsumed intent');

-- [F10] public_submit: business, submission, audit and (second call) the document
-- and the consumed intent, all written under RLS by the re-owned function.
set role portico_app;
select count(*) as n, coalesce(max(submission_id::text), '') as sid, coalesce(max(reference), '') as ref,
       coalesce(max(business_id::text), '') as bid
from public_submit(:'ta'::uuid, 'reg008', '{"q":1}'::jsonb,
                   '{"legal_name":"Submitted Co 008","contact_email":"owner@submitted008.test"}'::jsonb,
                   null, 'idem-' || :'slug') \gset ps1_
-- Replay of the same idempotency key: same submission, nothing new.
select count(*) as n, coalesce(max(submission_id::text), '') as sid
from public_submit(:'ta'::uuid, 'reg008', '{"q":1}'::jsonb,
                   '{"legal_name":"Submitted Co 008","contact_email":"owner@submitted008.test"}'::jsonb,
                   null, 'idem-' || :'slug') \gset ps2_
-- A second submission matching the same unclaimed business, with the issued upload attached.
select count(*) as n, coalesce(max(submission_id::text), '') as sid, coalesce(max(business_id::text), '') as bid
from public_submit(:'ta'::uuid, 'reg008', '{"q":2}'::jsonb,
                   '{"legal_name":"Submitted Co 008","contact_email":"owner@submitted008.test"}'::jsonb,
                   array[:'ui_skey']::text[], 'idem2-' || :'slug') \gset ps3_
reset role;
select pg_temp.s008_assert_true(
  :'ps1_n' = '1' and :'ps1_sid' <> '' and :'ps1_ref' ~ '^[0-9]{4}-[0-9]{6}$' and :'ps1_bid' <> ''
  and exists (select 1 from submission where id = :'ps1_sid'::uuid and tenant_id = :'ta'::uuid
                and business_id = :'ps1_bid'::uuid and reference = :'ps1_ref')
  and exists (select 1 from business where id = :'ps1_bid'::uuid and tenant_id = :'ta'::uuid
                and legal_name = 'Submitted Co 008' and account_id is null),
  '[F10] public_submit created the business and the submission with a reference');
select pg_temp.s008_assert_true(:'ps2_sid' = :'ps1_sid'
  and (select count(*) from submission where tenant_id = :'ta'::uuid and idempotency_key = 'idem-' || :'slug') = 1,
  '[F10] a replayed idempotency key returns the same submission and creates no second one');
select pg_temp.s008_assert_true(:'ps3_sid' <> :'ps1_sid' and :'ps3_bid' = :'ps1_bid',
  '[F10] a second submission matches the existing unclaimed business');
select pg_temp.s008_assert_true(
  exists (select 1 from submission_document where submission_id = :'ps3_sid'::uuid and storage_key = :'ui_skey')
  and exists (select 1 from upload_intent where storage_key = :'ui_skey' and consumed_at is not null),
  '[F10] public_submit attached the document and consumed the upload intent');
select pg_temp.s008_assert_eq(
  (select count(*) from audit_event where tenant_id = :'ta'::uuid and action = 'submission.created'
                                       and actor_type = 'system'), 2,
  '[F10] public_submit wrote one audit row per created submission');
select set_config('t008.ps1_sid', :'ps1_sid', false), set_config('t008.ps1_bid', :'ps1_bid', false);

-- ===========================================================================
-- claim_business(p_tenant, p_token_hash). The CALLER no longer names an account at all:
-- it is read from the verified session (app_account()), which must be a business actor's
-- own, active, verified account in the tenant.
-- ===========================================================================

-- [X1] The live exploit, both halves. Signed in as account A (acct), pass account B (acct2)
-- with a valid claim token. Against 004 this bound the business to B AND wrote an audit
-- row with actor_id = B. Now the three-argument form must not be callable at all, the
-- business must not be bound to B, and no audit row may carry B as its actor.
select set_config('app.actor_type', 'business', false);
select set_config('app.account_id', :'acct_id', false);
set role portico_auth;
do $t$
declare r text := 'accepted';
begin
  begin
    execute format('select claim_business(%L::uuid, %L, %L::uuid)',
                   current_setting('t008.ta'), (md5('tok-a-' || current_setting('t008.slug')) || md5('xtok-a-' || current_setting('t008.slug'))), current_setting('t008.acct2_id'));
  exception when undefined_function then r := 'undefined_function';
            when others then r := 'refused: ' || sqlerrm;
  end;
  perform set_config('t008.x1', r, false);
end $t$;
reset role;
select current_setting('t008.x1') as x1_result \gset
select pg_temp.s008_assert_true(:'x1_result' = 'undefined_function',
  '[X1] a caller-supplied account can no longer be passed to claim_business (3-arg call: ' || :'x1_result' || ')');
select pg_temp.s008_assert_true(
  (select account_id is distinct from :'acct2_id'::uuid from business where id = :'claim_biz_id'::uuid),
  '[X1] the business was NOT bound to the account the caller passed');
select pg_temp.s008_assert_eq(
  (select count(*) from audit_event where tenant_id = :'ta'::uuid and action = 'claim.consumed' and actor_id = :'acct2_id'::uuid), 0,
  '[X1] no audit row names the passed account as its actor');

-- [F11] Every refusal, by exact message; none consumes the token, claims the business or audits.
set role portico_auth;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('a session with no actor',                          'none',     '',                                     'not_authenticated'),
    ('a staff actor',                                    'staff',    '',                                     'not_authenticated'),
    ('a business actor with no account in the session',  'business', '',                                     'not_authenticated'),
    ('a session account of another tenant',              'business', current_setting('t008.acctb_id'),       'claim_account_not_eligible'),
    ('a session account that does not exist',            'business', '00000000-0000-0000-0000-0000000000aa', 'claim_account_not_eligible'),
    ('an account whose email is not verified',           'business', current_setting('t008.acctunv_id'),     'claim_account_not_eligible'),
    ('a suspended account',                              'business', current_setting('t008.acctsus_id'),     'claim_account_not_eligible')
  ) as v(label, actor, app_acct, expected)
  loop
    perform set_config('app.actor_type', c.actor, false);
    perform set_config('app.account_id', c.app_acct, false);
    msg := null;
    begin
      perform claim_business(current_setting('t008.ta')::uuid, (md5('tok-a-' || current_setting('t008.slug')) || md5('xtok-a-' || current_setting('t008.slug'))));
    exception when others then msg := sqlerrm;
    end;
    if msg is distinct from c.expected then
      raise exception 'FAIL [F11] %: expected %, got %', c.label, c.expected, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [F11] claim_business refuses %', c.label;
  end loop;

  -- A tenant that is not the session's.
  perform set_config('app.actor_type', 'business', false);
  perform set_config('app.account_id', current_setting('t008.acct_id'), false);
  msg := null;
  begin perform claim_business(gen_random_uuid(), (md5('tok-a-' || current_setting('t008.slug')) || md5('xtok-a-' || current_setting('t008.slug'))));
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'tenant_mismatch' then
    raise exception 'FAIL [F11] a foreign tenant: expected tenant_mismatch, got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [F11] claim_business refuses a foreign tenant argument';
  perform set_config('app.actor_type', 'none', false);
  perform set_config('app.account_id', '', false);
end $t$;
reset role;
select pg_temp.s008_assert_true(
  (select consumed_at is null from claim_token where token_hash = (md5('tok-a-' || :'slug') || md5('xtok-a-' || :'slug')))
  and (select account_id is null from business where id = :'claim_biz_id'::uuid)
  and not exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'claim.consumed'),
  '[F11] none of the refusals consumed the token, claimed the business, or wrote an audit row');

-- The business update policy is a second wall: acting as the definer role, account_id
-- may only be set to an account of the session tenant.
select set_config('app.actor_type', 'none', false);
set role portico_definer;
do $t$
declare msg text; n bigint;
begin
  begin
    update business set account_id = current_setting('t008.acctb_id')::uuid
    where id = current_setting('t008.claim_biz_id')::uuid;
  exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is null or msg not like '%row-level security%' then
    raise exception 'FAIL [F11] the definer set a business''s account_id to another tenant''s account: %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [F11] the definer role cannot set account_id to another tenant''s account';
  update business set account_id = current_setting('t008.acct_id')::uuid
  where id = current_setting('t008.claim_biz_id')::uuid;
  get diagnostics n = row_count;
  if n <> 1 then raise exception 'FAIL [F11] control: setting account_id to the tenant''s own account affected % rows', n; end if;
  raise notice 'pass  [F11] control: the definer role can set account_id to the tenant''s own account';
end $t$;
reset role;
update business set account_id = null where id = :'claim_biz_id'::uuid;

-- Happy path: a business actor claims, and the account bound and audited is the session's.
select set_config('app.actor_type', 'business', false);
select set_config('app.account_id', :'acct_id', false);
set role portico_auth;
select count(*) as n, coalesce(max(business_id::text), '') as bid
from claim_business(:'ta'::uuid, (md5('tok-a-' || :'slug') || md5('xtok-a-' || :'slug'))) \gset cb_
reset role;
select pg_temp.s008_assert_true(
  :'cb_n' = '1' and :'cb_bid' = :'claim_biz_id'
  and (select account_id = :'acct_id'::uuid from business where id = :'claim_biz_id'::uuid)
  and (select consumed_at is not null from claim_token where token_hash = (md5('tok-a-' || :'slug') || md5('xtok-a-' || :'slug'))),
  '[F11] claim_business bound the session''s own account and consumed the token');
select pg_temp.s008_assert_true(
  (select count(*) = 1 and bool_and(actor_type = 'business') and bool_and(actor_id = :'acct_id'::uuid)
   from audit_event where tenant_id = :'ta'::uuid and action = 'claim.consumed'),
  '[F11] claim_business wrote the audit row with the session''s account as the actor');

-- A second token for the now-claimed business, a consumed token, another tenant's token.
insert into claim_token (tenant_id, business_id, token_hash, expires_at)
values (:'ta'::uuid, :'claim_biz_id'::uuid, (md5('tok-a2-' || :'slug') || md5('xtok-a2-' || :'slug')), now() + interval '1 day'),
       -- tenant A's token pointing at tenant B's business: the business is not in this tenant
       (:'ta'::uuid, (select id from business where tenant_id = :'tb'::uuid and legal_name = 'Victim Biz 2 008'), (md5('tok-orphan-' || :'slug') || md5('xtok-orphan-' || :'slug')), now() + interval '1 day');
update claim_token set recipient_email = (select b.contact_email from business b where b.id = claim_token.business_id)
where recipient_email is null;
-- The orphan token's recipient is the SESSION account's address (acct2), exactly the foreign business's
-- contact_email, so the email binding cannot be what refuses it: only the tenant guard can.
update claim_token set recipient_email = 'acct2@s008.test'
where token_hash = md5('tok-orphan-' || :'slug') || md5('xtok-orphan-' || :'slug');
select set_config('app.account_id', :'acct2_id', false);
set role portico_auth;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('a business that is already claimed',        (md5('tok-a2-' || current_setting('t008.slug')) || md5('xtok-a2-' || current_setting('t008.slug'))), 'business_already_claimed'),
    ('a consumed claim token',                    (md5('tok-a-' || current_setting('t008.slug')) || md5('xtok-a-' || current_setting('t008.slug'))), 'claim_token_invalid'),
    ('another tenant''s claim token',             (md5('tok-b-' || current_setting('t008.slug')) || md5('xtok-b-' || current_setting('t008.slug'))), 'claim_token_invalid'),
    ('a token whose business is not in the tenant', (md5('tok-orphan-' || current_setting('t008.slug')) || md5('xtok-orphan-' || current_setting('t008.slug'))), 'claim_token_invalid')
  ) as v(label, token, expected)
  loop
    msg := null;
    begin perform claim_business(current_setting('t008.ta')::uuid, c.token);
    exception when others then msg := sqlerrm; end;
    if msg is distinct from c.expected then
      raise exception 'FAIL [F11] %: expected %, got %', c.label, c.expected, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [F11] claim_business refuses %', c.label;
  end loop;
end $t$;
reset role;
select set_config('app.actor_type', 'none', false);
select set_config('app.account_id', '', false);
select pg_temp.s008_assert_true(
  (select account_id = :'acct_id'::uuid from business where id = :'claim_biz_id'::uuid)
  and (select account_id is null from business where id = :'bizb_id'::uuid),
  '[F11] the first claimant keeps the business, and the other tenant''s business is still unclaimed');

-- ===========================================================================
-- The definer role itself is narrow. Acting as it with tenant A in the session
-- (only a superuser can: it is NOLOGIN), it reads, inserts and updates nothing that
-- belongs to tenant B, and cannot do what no function needs. Each denial has a
-- control that succeeds for tenant A, so a denial is the policy and not an empty table.
-- ===========================================================================

-- [A1] Reads. Every table the role can read, bar tenant itself (resolve_tenant is the
-- documented exception), shows tenant A rows and not one tenant B row.
set role portico_definer;
do $t$
declare t text; n bigint;
  ta uuid := current_setting('t008.ta')::uuid; tb uuid := current_setting('t008.tb')::uuid;
begin
  foreach t in array array['staff_user','business_account','business','claim_token','form_definition',
                           'submission','upload_intent','app_session','login_attempt'] loop
    execute format('select count(*) from %I where tenant_id = $1', t) into n using ta;
    if n = 0 then raise exception 'FAIL [A1] the definer sees no tenant A rows in % (a vacuous test)', t; end if;
    execute format('select count(*) from %I where tenant_id = $1', t) into n using tb;
    if n <> 0 then raise exception 'FAIL [A1] the definer read % tenant B row(s) from %', n, t; end if;
  end loop;
  raise notice 'pass  [A1] the definer reads tenant A and none of tenant B on all nine tables it can read';
end $t$;

-- [A1] Inserts of tenant B rows are refused by row-level security (not by a missing
-- privilege), and the same insert for tenant A is accepted.
do $t$
declare c record; msg text; n bigint;
  ta uuid := current_setting('t008.ta')::uuid; tb uuid := current_setting('t008.tb')::uuid;
  slug text := current_setting('t008.slug');
begin
  for c in select * from (values
    ('business',
      format('insert into business (tenant_id, legal_name, source) values (%L, ''a1'', ''staff'')', tb),
      format('insert into business (tenant_id, legal_name, source) values (%L, ''a1'', ''staff'')', ta)),
    ('submission',
      format('insert into submission (tenant_id, business_id, form_definition_id, form_version, data) values (%L, %L, %L, 1, ''{}'')', tb, current_setting('t008.bizb_id'), current_setting('t008.fdb_id')),
      format('insert into submission (tenant_id, business_id, form_definition_id, form_version, data) values (%L, %L, %L, 1, ''{}'')', ta, current_setting('t008.ps1_bid'), current_setting('t008.fda_id'))),
    ('submission_document',
      format('insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum) values (%L, %L, ''f'', ''application/pdf'', 1, %L, '''')', tb, current_setting('t008.subb_id'), 'a1b-' || slug),
      format('insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum) values (%L, %L, ''f'', ''application/pdf'', 1, %L, '''')', ta, current_setting('t008.ps1_sid'), 'a1a-' || slug)),
    ('upload_intent',
      format('insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at) values (%L, %L, ''application/pdf'', 1, now())', tb, 'a1ub-' || slug),
      format('insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at) values (%L, %L, ''application/pdf'', 1, now())', ta, 'a1ua-' || slug)),
    ('login_attempt',
      format('insert into login_attempt (tenant_id, actor_type, email, succeeded) values (%L, ''staff'', ''a1@s008.test'', false)', tb),
      format('insert into login_attempt (tenant_id, actor_type, email, succeeded) values (%L, ''staff'', ''a1@s008.test'', false)', ta)),
    ('audit_event',
      format('insert into audit_event (tenant_id, actor_type, action, entity_type) values (%L, ''system'', ''a1.probe'', ''a1'')', tb),
      format('insert into audit_event (tenant_id, actor_type, action, entity_type) values (%L, ''system'', ''a1.probe'', ''a1'')', ta))
  ) as v(tbl, other_tenant_sql, own_tenant_sql)
  loop
    msg := null;
    begin execute c.other_tenant_sql;
    exception when sqlstate '42501' then msg := sqlerrm; end;
    if msg is null or msg not like '%row-level security%' then
      raise exception 'FAIL [A1] the definer inserted a tenant B row into %: %', c.tbl, coalesce(msg, '(accepted)');
    end if;
    execute c.own_tenant_sql;
    raise notice 'pass  [A1] the definer cannot insert a tenant B row into %, and can insert a tenant A row', c.tbl;
  end loop;
end $t$;

-- [A1] tenant is the one table whose definer read policy is not simply tenant-bound,
-- because resolve_tenant runs before any tenant is known. With NO tenant in the session it
-- sees every tenant (that is the function's whole purpose); with one, only that one.
do $t$
declare n_own bigint; n_other bigint; n_none bigint; sl text := current_setting('t008.slug');
begin
  select count(*) into n_own   from tenant where tenant.slug = sl || '-a';
  select count(*) into n_other from tenant where tenant.slug = sl || '-b';
  if n_own <> 1 then raise exception 'FAIL [A1] the definer cannot read the session tenant (% rows)', n_own; end if;
  if n_other <> 0 then raise exception 'FAIL [A1] the definer read another tenant''s row from tenant'; end if;
  perform set_config('app.tenant_id', '', false);
  select count(*) into n_none from tenant where tenant.slug in (sl || '-a', sl || '-b');
  perform set_config('app.tenant_id', current_setting('t008.ta'), false);
  if n_none <> 2 then raise exception 'FAIL [A1] with no session tenant the definer should see both fixture tenants, saw %', n_none; end if;
  raise notice 'pass  [A1] the definer reads only the session tenant from tenant, and all of them when none is set';
end $t$;

-- [A1] A business row may only carry an account of the session tenant, on INSERT as on
-- UPDATE. Tenant A's own account and no account are accepted; tenant B's account is refused.
do $t$
declare msg text;
  ta uuid := current_setting('t008.ta')::uuid;
begin
  begin
    insert into business (tenant_id, account_id, legal_name, source)
    values (ta, current_setting('t008.acctb_id')::uuid, 'a1 foreign account', 'staff');
  exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is null or msg not like '%row-level security%' then
    raise exception 'FAIL [A1] the definer inserted a tenant A business bound to a tenant B account: %', coalesce(msg, '(accepted)');
  end if;
  insert into business (tenant_id, account_id, legal_name, source)
  values (ta, current_setting('t008.acct2_id')::uuid, 'a1 own account', 'staff');
  raise notice 'pass  [A1] the definer cannot insert a business bound to another tenant''s account, and can bind its own';
end $t$;

-- [A1] Updates of tenant B rows affect nothing; the same update on tenant A affects rows.
-- The first form (with a WHERE) also needs the table's SELECT policy.
do $t$
declare c record; n bigint;
  ta uuid := current_setting('t008.ta')::uuid; tb uuid := current_setting('t008.tb')::uuid;
begin
  for c in select * from (values
    ('staff_user',    'update staff_user    set failed_logins = failed_logins where tenant_id = %L'),
    ('business',      'update business      set account_id    = account_id    where tenant_id = %L'),
    ('claim_token',   'update claim_token   set consumed_at   = consumed_at   where tenant_id = %L'),
    ('upload_intent', 'update upload_intent set consumed_at   = consumed_at   where tenant_id = %L')
  ) as v(tbl, sql_template)
  loop
    execute format(c.sql_template, tb); get diagnostics n = row_count;
    if n <> 0 then raise exception 'FAIL [A1] the definer updated % tenant B row(s) in %', n, c.tbl; end if;
    execute format(c.sql_template, ta); get diagnostics n = row_count;
    if n = 0 then raise exception 'FAIL [A1] control: the definer updated no tenant A rows in %', c.tbl; end if;
    raise notice 'pass  [A1] the definer updates tenant A rows in %, and none of tenant B''s', c.tbl;
  end loop;
end $t$;

-- [A1] The same, with NO where clause and no column read, so the table's SELECT policy
-- is not consulted and the UPDATE policy's own tenant wall is all that stands between this
-- statement and every tenant's rows. The effect is checked as the privileged role.
update staff_user    set failed_logins = 7;
update business      set account_id    = null;
update claim_token   set consumed_at   = now();
update upload_intent set consumed_at   = now();
reset role;
select pg_temp.s008_assert_true(
  (select count(*) > 0 and bool_and(failed_logins = 7) from staff_user where tenant_id = :'ta'::uuid)
  and (select failed_logins = 0 from staff_user where id = :'victim_id'::uuid),
  '[A1] an unfiltered UPDATE of staff_user changed tenant A rows and left tenant B''s alone');
select pg_temp.s008_assert_true(
  (select count(*) > 0 and bool_and(account_id is null) from business where tenant_id = :'ta'::uuid)
  and (select count(*) = 1 and bool_and(account_id = :'acctb_id'::uuid) from business where tenant_id = :'tb'::uuid and legal_name = 'Bound Biz 008'),
  '[A1] an unfiltered UPDATE of business changed tenant A rows and left tenant B''s alone');
select pg_temp.s008_assert_true(
  (select count(*) > 0 and bool_and(consumed_at is not null) from claim_token where tenant_id = :'ta'::uuid)
  and (select count(*) > 0 and bool_and(consumed_at is null) from claim_token where tenant_id = :'tb'::uuid),
  '[A1] an unfiltered UPDATE of claim_token changed tenant A rows and left tenant B''s alone');
select pg_temp.s008_assert_true(
  (select count(*) > 0 and bool_and(consumed_at is not null) from upload_intent where tenant_id = :'ta'::uuid)
  and (select count(*) > 0 and bool_and(consumed_at is null) from upload_intent where tenant_id = :'tb'::uuid),
  '[A1] an unfiltered UPDATE of upload_intent changed tenant A rows and left tenant B''s alone');

-- [A2] The audit trail: the definer role writes 'system' rows, and 'business' rows only as
-- the business actor the session actually is. Never 'staff', whatever 005's role-less
-- audit_append would permit under a staff session, and never a business row naming someone else.
-- The restrictive policy is the wall; every refusal has a control that is accepted.
set role portico_definer;
do $t$
declare c record; msg text;
  ta uuid := current_setting('t008.ta')::uuid;
  acct text := current_setting('t008.acct_id'); acct2 text := current_setting('t008.acct2_id');
begin
  for c in select * from (values
    ('staff',    '',   'staff',    '',    false, 'a staff row under a staff session'),
    ('staff',    '',   'system',   '',    true,  'a system row under a staff session'),
    ('none',     '',   'business', acct,  false, 'a business row under no actor'),
    ('none',     '',   'system',   '',    true,  'a system row under no actor'),
    ('business', acct, 'business', acct2, false, 'a business row naming another account'),
    ('business', acct, 'staff',    '',    false, 'a staff row under a business session'),
    ('business', acct, 'business', acct,  true,  'a business row naming the session account')
  ) as v(sess, sess_acct, atype, aid, ok, label)
  loop
    perform set_config('app.actor_type', c.sess, false);
    perform set_config('app.account_id', c.sess_acct, false);
    msg := null;
    begin
      insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type)
      values (ta, c.atype, nullif(c.aid, '')::uuid, 'a2.probe', 'a2');
    exception when sqlstate '42501' then msg := sqlerrm; end;
    if c.ok and msg is not null then
      raise exception 'FAIL [A2] %: refused (%)', c.label, msg;
    elsif not c.ok and (msg is null or msg not like '%row-level security%') then
      raise exception 'FAIL [A2] %: accepted', c.label;
    end if;
    raise notice 'pass  [A2] the definer role, %: %', c.label, case when c.ok then 'accepted' else 'refused' end;
  end loop;
  perform set_config('app.actor_type', 'none', false);
  perform set_config('app.account_id', '', false);
end $t$;
reset role;
select set_config('app.actor_type', 'none', false);
select set_config('app.account_id', '', false);


-- [D1] And what no function needs, it cannot do.
select count(*) as n from staff_user where tenant_id = :'ta'::uuid \gset a_staff_
select count(*) as n from staff_user \gset all_staff_
set role portico_definer;
select count(*) as n from staff_user \gset def_staff_
do $t$ begin
  delete from staff_user;
  raise exception 'FAIL [D1] portico_definer was allowed to delete staff';
exception when insufficient_privilege then raise notice 'pass  [D1] portico_definer cannot delete from staff_user';
end $t$;
do $t$ begin
  perform count(*) from audit_event;
  raise exception 'FAIL [D1] portico_definer was allowed to read audit_event';
exception when insufficient_privilege then raise notice 'pass  [D1] portico_definer cannot read audit_event';
end $t$;
do $t$ begin
  update business set legal_name = 'tampered';
  raise exception 'FAIL [D1] portico_definer was allowed to update business.legal_name';
exception when insufficient_privilege then raise notice 'pass  [D1] portico_definer cannot update business.legal_name';
end $t$;
reset role;
select pg_temp.s008_assert_true(:'def_staff_n' = :'a_staff_n' and :'all_staff_n'::bigint > :'a_staff_n'::bigint,
  '[D1] portico_definer sees only the session tenant''s staff rows');

-- Cleanup (privileged): tenants cascade to every fixture row.
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');
