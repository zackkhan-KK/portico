-- Proves 010 (and 990, which pins who may execute what): server-side sessions, one-time tokens, the claim email
-- binding and business sign-in, through narrow definer functions, on TWO login roles.
--   * Every function is exercised AS the login role that may execute it: portico_auth for sign-in and claim
--     (session_create, token_issue, token_consume, register_business_account, claim_business, the lockout functions),
--     portico_app for the request path (session_validate, session_revoke, session_revoke_all, record_app_auth_event).
--     Its EFFECT is asserted (rows, audit rows, counters), not just that the call did not error.
--   * The contract: who can execute what is the pin in role_execute_pin (E2/E3/E5), portico_auth holds no privilege on any
--     table, column or sequence (X1/X2), portico_app minting a session or a claim link is 42501 (X3), and portico_app can write
--     none of staff_user, business_account, claim_token, app_session, auth_token, login_attempt, nor business.account_id
--     (P1-P6, INJ, BA). INJ and BA are injection-shaped: the role sets a staff identity for itself and then tries.
--   * Audit: auth.login_succeeded, auth.locked, auth.email_verified and the replaced-session revocation are written inside
--     the function that did the work, with actor attribution that cannot name another actor (AU, AP), and the request path may
--     record auth.logout only (AE).
--   * Every definer policy 010 adds is exercised AS portico_definer with tenant A in the session (reads, inserts and
--     unfiltered updates of tenant B rows), each denial with a tenant A control.
--   * 990 is idempotent and fails closed (GR), 010 normalises a pre-existing portico_auth (RL).
-- The pass count registered in setup.sh, CI and bin/status.sh is exact; registration fails if the three disagree.
--
-- Self-seeding under a unique slug, ids captured as the privileged role; pg_temp helpers are only ever
-- called as the privileged role, never under `set role`.
\set ON_ERROR_STOP on

create or replace function pg_temp.s010_true(cond boolean, label text) returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

delete from tenant where slug like 's010-%';

select 's010-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'S010 A'), (:'slug' || '-b', 'S010 B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset

insert into staff_user (tenant_id, email, password_hash, display_name, role, failed_logins, locked_until, status)
values (:'ta'::uuid, 'staff1@s010.test', 'H', 'Staff One',  'staff_reviewer', 4, null, 'active'),
       (:'ta'::uuid, 'staff2@s010.test', 'H', 'Staff Two',  'staff_viewer',   0, null, 'suspended'),
       (:'ta'::uuid, 'staffv@s010.test', 'H', 'Staff View', 'staff_viewer',   0, null, 'active'),
       (:'ta'::uuid, 'staffl@s010.test', 'H', 'Staff Lock', 'staff_reviewer', 0, now() + interval '10 minutes', 'active'),
       (:'tb'::uuid, 'staffb@s010.test', 'H', 'Staff B',    'staff_admin',    0, null, 'active');

insert into business_account (tenant_id, email, password_hash, status, email_verified_at, failed_logins, locked_until)
values (:'ta'::uuid, 'ok@s010.test',    '$argon2id$x', 'active',    now(), 3, null),
       (:'ta'::uuid, 'unv@s010.test',   '$argon2id$x', 'pending',   null,  0, null),
       (:'ta'::uuid, 'sus@s010.test',   '$argon2id$x', 'suspended', now(), 0, null),
       (:'ta'::uuid, 'lock@s010.test',  '$argon2id$x', 'active',    now(), 9, null),
       (:'ta'::uuid, 'nine@s010.test',  '$argon2id$x', 'active',    now(), 8, null),
       (:'ta'::uuid, 'acl@s010.test',   '$argon2id$x', 'active',    now(), 0, now() + interval '10 minutes'),
       (:'tb'::uuid, 'b@s010.test',     '$argon2id$x', 'active',    now(), 0, null);

insert into business (tenant_id, legal_name, contact_email, source)
values (:'ta'::uuid, 'Claim Co A',  'owner-a@s010.test',  'migration'),
       (:'ta'::uuid, 'Claim Co A2', 'owner-a2@s010.test', 'migration'),
       (:'ta'::uuid, 'Claimed Co',  'owner-c@s010.test',  'migration'),
       (:'ta'::uuid, 'Claim Co E',  'owner-e@s010.test',  'migration'),
       (:'ta'::uuid, 'Claim Co F',  'owner-f@s010.test',  'migration'),
       (:'ta'::uuid, 'Claim Co G',  'owner-g@s010.test',  'migration'),
       (:'tb'::uuid, 'Claim Co B',  'owner-b@s010.test',  'migration');

select (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'staff1@s010.test') as st1,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'staff2@s010.test') as st2,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'staffv@s010.test') as stv,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'staffl@s010.test') as stl,
       (select id::text from staff_user where tenant_id = :'tb'::uuid and email = 'staffb@s010.test') as stb,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'ok@s010.test')   as acc_ok,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'unv@s010.test')  as acc_unv,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'sus@s010.test')  as acc_sus,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'lock@s010.test') as acc_lock,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'nine@s010.test') as acc_nine,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'acl@s010.test')  as acc_acl,
       (select id::text from business_account where tenant_id = :'tb'::uuid and email = 'b@s010.test')    as acc_b,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co A')  as biz_a,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co A2') as biz_a2,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claimed Co')  as biz_c,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co E')  as biz_e,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co F')  as biz_f,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co G')  as biz_g,
       (select id::text from business where tenant_id = :'tb'::uuid and legal_name = 'Claim Co B')  as biz_b \gset
update business set account_id = :'acc_ok'::uuid where id = :'biz_c'::uuid;

-- Token hashes (64 hex), derived from the slug so reruns never collide.
select encode(digest('h-staff-'   || :'slug', 'sha256'), 'hex') as h_staff,
       encode(digest('h-biz-'     || :'slug', 'sha256'), 'hex') as h_biz,
       encode(digest('h-staffb-'  || :'slug', 'sha256'), 'hex') as h_staffb,
       encode(digest('h-tok1-'    || :'slug', 'sha256'), 'hex') as h_tok1,
       encode(digest('h-tok2-'    || :'slug', 'sha256'), 'hex') as h_tok2,
       encode(digest('h-tokb-'    || :'slug', 'sha256'), 'hex') as h_tok_b,
       encode(digest('h-tokexp-'  || :'slug', 'sha256'), 'hex') as h_tok_exp,
       encode(digest('h-tokc-'    || :'slug', 'sha256'), 'hex') as h_tok_c,
       encode(digest('h-toke-'    || :'slug', 'sha256'), 'hex') as h_tok_e,
       encode(digest('h-tokf-'    || :'slug', 'sha256'), 'hex') as h_tok_f,
       encode(digest('h-tokg-'    || :'slug', 'sha256'), 'hex') as h_tok_g,
       encode(digest('h-tokleak-' || :'slug', 'sha256'), 'hex') as h_tok_leak,
       encode(digest('h-ver-'     || :'slug', 'sha256'), 'hex') as h_ver,
       encode(digest('h-rv1-'     || :'slug', 'sha256'), 'hex') as h_rv1,
       encode(digest('h-rv2-'     || :'slug', 'sha256'), 'hex') as h_rv2,
       encode(digest('h-rv3-'     || :'slug', 'sha256'), 'hex') as h_rv3,
       encode(digest('h-sessexp-' || :'slug', 'sha256'), 'hex') as h_sess_exp,
       encode(digest('h-sessidle-'|| :'slug', 'sha256'), 'hex') as h_sess_idle,
       encode(digest('h-pw1-'     || :'slug', 'sha256'), 'hex') as h_pw1,
       encode(digest('h-pw2-'     || :'slug', 'sha256'), 'hex') as h_pw2,
       encode(digest('h-rep0-'    || :'slug', 'sha256'), 'hex') as h_rep0,
       encode(digest('h-rep1-'    || :'slug', 'sha256'), 'hex') as h_rep1,
       encode(digest('h-rep2-'    || :'slug', 'sha256'), 'hex') as h_rep2,
       encode(digest('h-rep3-'    || :'slug', 'sha256'), 'hex') as h_rep3,
       encode(digest('h-rep4-'    || :'slug', 'sha256'), 'hex') as h_rep4,
       encode(digest('h-rb-'      || :'slug', 'sha256'), 'hex') as h_rb,
       encode(digest('h-x1-'      || :'slug', 'sha256'), 'hex') as h_x1,
       encode(digest('h-x2-'      || :'slug', 'sha256'), 'hex') as h_x2,
       encode(digest('h-xv-'      || :'slug', 'sha256'), 'hex') as h_xv,
       encode(digest('h-fresh-'   || :'slug', 'sha256'), 'hex') as h_fresh,
       encode(digest('h-refuse-'  || :'slug', 'sha256'), 'hex') as h_refuse \gset

-- Tenant B rows, so "reads zero of B" is not vacuous; and the tokens the cases below need.
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'tb'::uuid, 'staff', :'stb'::uuid, :'h_staffb', now() + interval '1 hour');
insert into auth_token (tenant_id, purpose, account_id, email, token_hash, expires_at)
values (:'ta'::uuid, 'email_verification', :'acc_unv'::uuid, 'unv@s010.test', :'h_ver', now() + interval '1 day'),
       (:'tb'::uuid, 'email_verification', :'acc_b'::uuid, 'b@s010.test', encode(digest('h-verb-' || :'slug', 'sha256'), 'hex'), now() + interval '1 day');
-- Claim tokens inserted directly, as a legacy or foreign token would be: with the recipient they were
-- issued to where there is one. h_tok_exp is created in the past so that it can be expired.
insert into claim_token (tenant_id, business_id, token_hash, recipient_email, created_at, expires_at)
values (:'tb'::uuid, :'biz_b'::uuid,  :'h_tok_b',   'owner-b@s010.test',  now(), now() + interval '1 day'),
       (:'ta'::uuid, :'biz_a2'::uuid, :'h_tok_exp', 'owner-a2@s010.test', now() - interval '2 hours', now() - interval '1 hour'),
       (:'ta'::uuid, :'biz_c'::uuid,  :'h_tok_c',   'owner-c@s010.test',  now(), now() + interval '1 day'),
       (:'ta'::uuid, :'biz_g'::uuid,  :'h_tok_g',   null,                 now(), now() + interval '1 day');

select set_config('t010.' || k, v, false)
from (values
  ('ta', :'ta'), ('tb', :'tb'), ('slug', :'slug'),
  ('st1', :'st1'), ('st2', :'st2'), ('stv', :'stv'), ('stl', :'stl'), ('stb', :'stb'),
  ('acc_ok', :'acc_ok'), ('acc_unv', :'acc_unv'), ('acc_sus', :'acc_sus'), ('acc_lock', :'acc_lock'),
  ('acc_nine', :'acc_nine'), ('acc_acl', :'acc_acl'), ('acc_b', :'acc_b'),
  ('biz_a', :'biz_a'), ('biz_a2', :'biz_a2'), ('biz_c', :'biz_c'), ('biz_e', :'biz_e'),
  ('biz_f', :'biz_f'), ('biz_g', :'biz_g'), ('biz_b', :'biz_b'),
  ('h_staff', :'h_staff'), ('h_biz', :'h_biz'), ('h_staffb', :'h_staffb'), ('h_tok1', :'h_tok1'),
  ('h_tok2', :'h_tok2'), ('h_tok_b', :'h_tok_b'), ('h_tok_exp', :'h_tok_exp'), ('h_tok_c', :'h_tok_c'),
  ('h_tok_e', :'h_tok_e'), ('h_tok_f', :'h_tok_f'), ('h_tok_g', :'h_tok_g'), ('h_tok_leak', :'h_tok_leak'),
  ('h_ver', :'h_ver'), ('h_rv1', :'h_rv1'), ('h_refuse', :'h_refuse')) as t(k, v);

select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false),
       set_config('app.account_id', '', false), set_config('app.staff_id', '', false);

-- ===========================================================================
-- Structure
-- ===========================================================================

-- [P] portico_app can READ the three tables (under staff_only) and WRITE none of them.
select pg_temp.s010_true(
  has_table_privilege('portico_app', 'app_session', 'select')
  and not has_table_privilege('portico_app', 'app_session', 'insert')
  and not has_table_privilege('portico_app', 'app_session', 'update')
  and not has_table_privilege('portico_app', 'app_session', 'delete')
  and not has_table_privilege('portico_app', 'app_session', 'truncate'),
  '[P1] portico_app may select app_session and may not insert, update, delete or truncate it');
select pg_temp.s010_true(
  has_table_privilege('portico_app', 'auth_token', 'select')
  and not has_table_privilege('portico_app', 'auth_token', 'insert')
  and not has_table_privilege('portico_app', 'auth_token', 'update')
  and not has_table_privilege('portico_app', 'auth_token', 'delete')
  and not has_table_privilege('portico_app', 'auth_token', 'truncate'),
  '[P2] portico_app may select auth_token and may not insert, update, delete or truncate it');
select pg_temp.s010_true(
  has_table_privilege('portico_app', 'login_attempt', 'select')
  and not has_table_privilege('portico_app', 'login_attempt', 'insert')
  and not has_table_privilege('portico_app', 'login_attempt', 'update')
  and not has_table_privilege('portico_app', 'login_attempt', 'delete')
  and not has_table_privilege('portico_app', 'login_attempt', 'truncate'),
  '[P3] portico_app may select login_attempt and may not insert, update, delete or truncate it');
select pg_temp.s010_true(
  has_table_privilege('portico_app', 'claim_token', 'select')
  and not has_table_privilege('portico_app', 'claim_token', 'insert')
  and not has_table_privilege('portico_app', 'claim_token', 'update')
  and not has_table_privilege('portico_app', 'claim_token', 'delete')
  and not has_table_privilege('portico_app', 'claim_token', 'truncate')
  and not has_any_column_privilege('portico_app', 'claim_token', 'insert, update'),
  '[P4] portico_app may select claim_token and may not insert, update, delete or truncate it');
select pg_temp.s010_true(
  has_table_privilege('portico_app', 'business_account', 'select')
  and not has_table_privilege('portico_app', 'business_account', 'insert')
  and not has_table_privilege('portico_app', 'business_account', 'update')
  and not has_table_privilege('portico_app', 'business_account', 'delete')
  and not has_any_column_privilege('portico_app', 'business_account', 'insert, update'),
  '[P5] portico_app may select business_account and may not insert, update or delete it (accounts exist only through register_business_account)');

-- [E] No definer function is executable by PUBLIC; portico_app can execute every one 010 added.
select pg_temp.s010_true(
  not exists (select 1 from pg_proc p join pg_namespace n on n.oid = p.pronamespace
              where n.nspname = 'public' and p.prosecdef and has_function_privilege('public', p.oid, 'execute')),
  '[E1] PUBLIC may execute no security definer function');
-- [E2]/[E3] The EXACT set each login role may execute is the pin that 990_role_grants.sql records in role_execute_pin
-- (the same list DbRoleGuard reads at startup): a function added, or a grant left behind, in either direction, fails here.
-- portico_app serves the request path (sessions are validated and revoked there, public forms are served);
-- portico_auth serves sign-in and claim (the only role that can mint a session or a claim link).
select pg_temp.s010_true(
  -- the pin IS this literal list (so editing 990 without editing this fails), and the real EXECUTE equals the pin.
  -- Eleven from 010/011 and the two export functions of 012 (the chain this suite runs on always includes 012).
  (select count(*) = 13 and bool_and(signature = any (array[
      'delete_own_unconsumed_upload_keys(uuid,text[])', 'record_upload_refusal(uuid,text,text)', 'get_active_form(uuid,text)', 'issue_upload_intent(uuid,text,bigint,text,text,text)', 'list_active_forms(uuid)',
      'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)', 'record_app_auth_event(uuid,text,citext,inet,jsonb)',
      'resolve_tenant(text)', 'session_revoke(uuid,text)', 'session_revoke_all(uuid,text)', 'session_validate(uuid,text)',
      'export_request(uuid,text,text,integer)', 'export_download_open(uuid,uuid,integer)']))
   from role_execute_pin where role_name = 'portico_app')
  and (select array_agg(p.oid::regprocedure::text order by p.oid::regprocedure::text)
       from pg_proc p join pg_namespace n on n.oid = p.pronamespace
       where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_app', p.oid, 'execute'))
      = (select array_agg(signature order by signature) from role_execute_pin where role_name = 'portico_app'),
  '[E2] portico_app may execute exactly its pinned definer functions (eleven from 010/011, two from 012)');
select pg_temp.s010_true(
  (select count(*) = 14 and bool_and(signature = any (array[
      'begin_business_login(uuid,citext)', 'begin_staff_login(uuid,citext)', 'claim_business(uuid,text)',
      'record_auth_event(uuid,text,citext,inet,jsonb)', 'record_business_login_failure(uuid,uuid)',
      'record_login_attempt(uuid,text,citext,boolean,inet)', 'record_staff_login_failure(uuid,uuid)',
      'register_business_account(uuid,text,text)', 'resolve_business_login(uuid,citext)', 'resolve_staff_login(uuid,citext)',
      'session_create(uuid,text,inet,text,text)', 'session_validate(uuid,text)', 'token_consume(uuid,text,text,boolean)',
      'token_issue(uuid,text,text,uuid,citext)']))
   from role_execute_pin where role_name = 'portico_auth')
  and (select array_agg(p.oid::regprocedure::text order by p.oid::regprocedure::text)
       from pg_proc p join pg_namespace n on n.oid = p.pronamespace
       where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_auth', p.oid, 'execute'))
      = (select array_agg(signature order by signature) from role_execute_pin where role_name = 'portico_auth'),
  '[E3] portico_auth may execute exactly its pinned definer functions (fourteen)');
select pg_temp.s010_true(
  (select count(*) = 18 and bool_and(signature = any (array[
      'export_purge_candidates(uuid,integer,uuid)', 'export_purge_mark(uuid,uuid,boolean)', 'export_part_purgeable(uuid,text[])', 'export_purge_tenants()',
      'delete_unconsumed_upload_keys(uuid,text[],interval)', 'known_storage_keys(uuid,text[])', 'list_pending_documents(uuid,timestamp with time zone,uuid)',
      'list_tenants_with_pending()', 'list_tenant_ids()', 'list_unconsumed_upload_keys(uuid,interval)', 'set_document_scan_status(uuid,text,text)',
      'export_tenants_with_work()', 'export_claim(uuid,integer)', 'export_renew_lease(uuid,uuid,integer,integer)',
      'export_businesses_page(uuid,uuid,integer,uuid,integer)', 'export_submissions_page(uuid,uuid,integer,uuid,integer)',
      'export_complete(uuid,uuid,integer,text,bigint)', 'export_fail(uuid,uuid,integer,text)']))
   from role_execute_pin where role_name = 'portico_scanner')
  and (select array_agg(p.oid::regprocedure::text order by p.oid::regprocedure::text)
       from pg_proc p join pg_namespace n on n.oid = p.pronamespace
       where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_scanner', p.oid, 'execute'))
      = (select array_agg(signature order by signature) from role_execute_pin where role_name = 'portico_scanner'),
  '[E3b] portico_scanner may execute exactly its pinned definer functions (eighteen): the scan and sweep set (seven), the export worker set (seven) and the export retention set (four), and nothing of the request path or of sign-in');
select pg_temp.s010_true(
  not exists (select 1 from role_execute_pin where role_name in ('portico_app', 'portico_auth') and signature in
                ('set_document_scan_status(uuid,text,text)', 'list_pending_documents(uuid,timestamp with time zone,uuid)', 'list_tenant_ids()', 'list_tenants_with_pending()', 'list_unconsumed_upload_keys(uuid,interval)',
                 'delete_unconsumed_upload_keys(uuid,text[],interval)', 'known_storage_keys(uuid,text[])'))
  and not exists (select 1 from role_execute_pin where role_name = 'portico_scanner' and signature in
                ('session_create(uuid,text,inet,text,text)', 'token_issue(uuid,text,text,uuid,citext)', 'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)',
                 'issue_upload_intent(uuid,text,bigint,text,text,text)', 'session_validate(uuid,text)')),
  '[E3c] the three exclusive sets do not overlap where they must not: the verdict and the sweep are the scanner''s alone; the scanner mints no session and takes no submission');
select pg_temp.s010_true(
  not exists (select 1 from role_execute_pin where role_name = 'portico_app' and signature in
                ('session_create(uuid,text,inet,text,text)', 'token_issue(uuid,text,text,uuid,citext)', 'register_business_account(uuid,text,text)',
                 'claim_business(uuid,text)', 'token_consume(uuid,text,text,boolean)', 'begin_staff_login(uuid,citext)', 'resolve_staff_login(uuid,citext)'))
  and exists (select 1 from role_execute_pin where role_name = 'portico_auth' and signature = 'session_create(uuid,text,inet,text,text)')
  and exists (select 1 from role_execute_pin where role_name = 'portico_auth' and signature = 'token_issue(uuid,text,text,uuid,citext)'),
  '[E5] the pin keeps session minting, claim tokens, account creation and the lockout functions off portico_app');
-- [GR] 990 is idempotent and fails closed. Re-applied, nothing changes; with a pinned signature gone, it refuses.
select md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, ''), ',' order by p.oid::regprocedure::text)) as gr_before
from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef \gset
\ir ../migrations/990_role_grants.sql
select md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, ''), ',' order by p.oid::regprocedure::text)) as gr_after
from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef \gset
select pg_temp.s010_true(:'gr_before' = :'gr_after', '[GR1] re-applying 990 changes no function ACL (it is idempotent)');
\unset LAST_ERROR_MESSAGE
\set ON_ERROR_STOP off
begin;
alter function token_consume(uuid, text, text, boolean) rename to token_consume_renamed;
\ir ../migrations/990_role_grants.sql
rollback;
\set ON_ERROR_STOP on
\if :{?LAST_ERROR_MESSAGE}
  select pg_temp.s010_true(:'LAST_ERROR_MESSAGE' like '990: token_consume(uuid,text,text,boolean) is pinned for portico_auth but does not exist%',
    '[GR2] 990 refuses to run when a pinned signature does not exist');
\else
  select pg_temp.s010_true(false, '[GR2] 990 refused to run with a pinned signature missing (it ran)');
\endif
select pg_temp.s010_true(to_regprocedure('token_consume(uuid,text,text,boolean)') is not null, '[GR2] the rolled-back rename left the function as it was');
-- [GR3] A NEW security-definer function that nobody decided about (not pinned to a role, not on the executable-by-nobody list) makes
-- 990 refuse: "default-deny" must be a decision, not an omission.
\unset LAST_ERROR_MESSAGE
\set ON_ERROR_STOP off
begin;
create function public.gr3_undecided() returns int language sql security definer set search_path = pg_catalog, public, pg_temp as 'select 1';
alter function public.gr3_undecided() owner to portico_definer;
\ir ../migrations/990_role_grants.sql
rollback;
\set ON_ERROR_STOP on
\if :{?LAST_ERROR_MESSAGE}
  select pg_temp.s010_true(:'LAST_ERROR_MESSAGE' like '990: security-definer function gr3_undecided()%is neither pinned to a role nor on the executable-by-nobody list',
    '[GR3] 990 refuses a security-definer function that is neither pinned nor on the executable-by-nobody list');
\else
  select pg_temp.s010_true(false, '[GR3] 990 accepted a security-definer function nobody had decided about');
\endif
select pg_temp.s010_true(to_regprocedure('gr3_undecided()') is null, '[GR3] and the rolled-back probe function is gone');
select pg_temp.s010_true(
  not has_function_privilege('portico_app', 'invalidate_claim_tokens_on_email_change()', 'execute')
  and not has_function_privilege('portico_auth', 'invalidate_claim_tokens_on_email_change()', 'execute')
  and not has_function_privilege('portico_app', 'resolve_session(uuid,text)', 'execute')
  and not has_function_privilege('portico_auth', 'resolve_session(uuid,text)', 'execute'),
  '[E4] neither login role may execute the trigger function or the retired resolve_session');

-- [X] portico_auth: a login-only role with NO table privileges, and the only way to mint a session or a link.
select pg_temp.s010_true(
  exists (select 1 from pg_roles where rolname = 'portico_auth' and not rolsuper and not rolbypassrls and not rolcreaterole
                                   and not rolcreatedb and not rolreplication)
  and not exists (select 1 from pg_auth_members m join pg_roles r on r.oid = m.roleid
                  where m.member = 'portico_auth'::regrole and (r.rolsuper or r.rolbypassrls or r.rolname = 'portico_definer')),
  '[X1] portico_auth exists, is NOSUPERUSER and NOBYPASSRLS, and is a member of no privileged role or the definer');
select pg_temp.s010_true(
  not exists (select 1 from pg_class c join pg_namespace n on n.oid = c.relnamespace
              where n.nspname = 'public' and c.relkind in ('r', 'v', 'm', 'p', 'f')
                and (has_table_privilege('portico_auth', c.oid, 'select, insert, update, delete, truncate, references, trigger')
                     or has_any_column_privilege('portico_auth', c.oid, 'select, insert, update, references')))
  and not exists (select 1 from pg_class c join pg_namespace n on n.oid = c.relnamespace
                  where n.nspname = 'public'
                    and case when c.relkind = 'S' then has_sequence_privilege('portico_auth', c.oid, 'usage, select, update') else false end),
  '[X2] portico_auth holds no privilege on any table, column or sequence');

-- [X2b] portico_scanner (011, pinned by 990): the same shape as portico_auth, and nobody may be a member of it. set_document_scan_status checks that the SESSION user is a
-- member of portico_scanner, so a login that were a member (the request path's, say) would pass that check.
select pg_temp.s010_true(
  exists (select 1 from pg_roles where rolname = 'portico_scanner' and not rolsuper and not rolbypassrls and not rolcreaterole and not rolcreatedb and not rolreplication)
  and not exists (select 1 from pg_auth_members m join pg_roles r on r.oid = m.roleid
                  where m.member = 'portico_scanner'::regrole),
  '[X2b] portico_scanner exists, is NOSUPERUSER and NOBYPASSRLS, and is a member of no role at all');
select pg_temp.s010_true(
  not exists (select 1 from pg_auth_members m join pg_roles r on r.oid = m.member
              where m.roleid = 'portico_scanner'::regrole and not r.rolsuper),
  '[X2b] no non-superuser role is a member of portico_scanner (the verdict function would take its login for the scanner)');
select pg_temp.s010_true(
  not exists (select 1 from pg_class c join pg_namespace n on n.oid = c.relnamespace
              where n.nspname = 'public' and c.relkind in ('r', 'v', 'm', 'p', 'f')
                and (has_table_privilege('portico_scanner', c.oid, 'select, insert, update, delete, truncate, references, trigger')
                     or has_any_column_privilege('portico_scanner', c.oid, 'select, insert, update, references')))
  and not exists (select 1 from pg_class c join pg_namespace n on n.oid = c.relnamespace
                  where n.nspname = 'public'
                    and case when c.relkind = 'S' then has_sequence_privilege('portico_scanner', c.oid, 'usage, select, update') else false end),
  '[X2b] portico_scanner holds no privilege on any table, column or sequence');

-- [X3] THE mint. portico_app can set its own identity (it has to: the middleware does), and then calls
-- session_create or token_issue. That must be refused by privilege, before any function body runs.
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_app;
do $t$
declare msg text; st text;
begin
  begin perform * from session_create(current_setting('t010.ta')::uuid, current_setting('t010.h_refuse'), null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for function session_create%' then
    raise exception 'FAIL [X3] portico_app minted (or was refused for another reason) with a staff identity of its own choosing: % %', st, coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [X3] portico_app with a staff identity it set itself cannot call session_create (42501)';

  msg := null; st := null;
  begin perform * from token_issue(current_setting('t010.ta')::uuid, 'claim_invitation', current_setting('t010.h_tok1'),
                                   current_setting('t010.biz_a')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for function token_issue%' then
    raise exception 'FAIL [X3] portico_app issued a claim link with a staff identity of its own choosing: % %', st, coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [X3] portico_app with a staff identity it set itself cannot call token_issue (42501)';

  perform set_config('app.actor_type', 'business', false);
  perform set_config('app.staff_id', '', false);
  perform set_config('app.account_id', current_setting('t010.acc_ok'), false);
  msg := null; st := null;
  begin perform * from session_create(current_setting('t010.ta')::uuid, current_setting('t010.h_refuse'), null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for function session_create%' then
    raise exception 'FAIL [X3] portico_app minted a business session with an account identity of its own choosing: % %', st, coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [X3] portico_app with a business identity it set itself cannot call session_create (42501)';
end $t$;
reset role;
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.account_id', '', false);
select pg_temp.s010_true(not exists (select 1 from app_session where token_hash = :'h_refuse')
  and not exists (select 1 from claim_token where token_hash = :'h_tok1'),
  '[X3] and nothing was minted');

-- [INJ] THE OTHER WAY IN. The mint above is closed, but a login can also be MADE by rewriting a staff member's
-- password hash and MFA secret and then signing in normally. An SQL injection in the request path runs as portico_app
-- with whatever identity it sets for itself. It must not be able to write staff_user at all.
select pg_temp.s010_true(
  has_table_privilege('portico_app', 'staff_user', 'select')
  and not has_table_privilege('portico_app', 'staff_user', 'insert')
  and not has_table_privilege('portico_app', 'staff_user', 'update')
  and not has_table_privilege('portico_app', 'staff_user', 'delete')
  and not has_table_privilege('portico_app', 'staff_user', 'truncate')
  and not has_any_column_privilege('portico_app', 'staff_user', 'insert, update'),
  '[P6] portico_app may select staff_user and may not insert, update, delete or truncate it');
select password_hash as inj_hash_before, coalesce(mfa_secret, '') as inj_mfa_before, role as inj_role_before
from staff_user where id = :'stv'::uuid \gset
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_app;
do $t$
declare c record; msg text; st text; stv text := current_setting('t010.stv'); ta text := current_setting('t010.ta');
begin
  for c in select * from (values
    ('reset a staff member''s password hash', format('update staff_user set password_hash = ''ATTACKER'' where id = %L', stv)),
    ('replace a staff member''s MFA secret',   format('update staff_user set mfa_secret = ''ATTACKER'', mfa_enrolled_at = now() where id = %L', stv)),
    ('raise a staff member''s own role',       format('update staff_user set role = ''staff_admin'' where id = %L', stv)),
    ('unlock and reactivate an account',       format('update staff_user set status = ''active'', locked_until = null, failed_logins = 0 where id = %L', stv)),
    ('create a staff member',                  format('insert into staff_user (tenant_id, email, password_hash, display_name, role) values (%L, ''inj@s010.test'', ''H'', ''Inj'', ''staff_admin'')', ta)),
    ('remove a staff member',                  format('delete from staff_user where id = %L', stv)),
    ('truncate the table',                     'truncate staff_user')
  ) as v(label, stmt)
  loop
    msg := null; st := null;
    begin execute c.stmt; exception when others then msg := sqlerrm; st := sqlstate; end;
    if st is distinct from '42501' or msg not like 'permission denied for table staff_user%' then
      raise exception 'FAIL [INJ] portico_app with a staff identity of its own choosing could % : % %', c.label, coalesce(st, '-'), coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [INJ] portico_app cannot %', c.label;
  end loop;
end $t$;
reset role;
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
select pg_temp.s010_true(
  (select password_hash = :'inj_hash_before' and coalesce(mfa_secret, '') = :'inj_mfa_before' and role = :'inj_role_before'
   from staff_user where id = :'stv'::uuid)
  and not exists (select 1 from staff_user where email = 'inj@s010.test'),
  '[INJ] and no staff row changed');

-- [C] Integrity: a malformed hash, an expiry not after creation, a second open token, and the indexes.
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('app_session', format('insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values (%L, ''staff'', %L, ''NOT-HEX'', now() + interval ''1 hour'')', current_setting('t010.ta'), current_setting('t010.st1'))),
    ('auth_token',  format('insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values (%L, ''staff_invitation'', ''x@y.test'', ''NOT-HEX'', now() + interval ''1 hour'')', current_setting('t010.ta'))),
    ('claim_token', format('insert into claim_token (tenant_id, business_id, token_hash, expires_at) values (%L, %L, ''NOT-HEX'', now() + interval ''1 hour'')', current_setting('t010.ta'), current_setting('t010.biz_e')))
  ) as v(tbl, stmt)
  loop
    msg := null;
    begin execute c.stmt; exception when check_violation then msg := sqlerrm; end;
    if msg is null or msg not like '%hash_hex%' then
      raise exception 'FAIL [C1] % accepted a token hash that is not 64 lowercase hex: %', c.tbl, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [C1] % refuses a token hash that is not 64 lowercase hex', c.tbl;
  end loop;

  for c in select * from (values
    ('app_session', format('insert into app_session (tenant_id, actor_type, staff_id, token_hash, issued_at, expires_at) values (%L, ''staff'', %L, repeat(''a'', 64), now(), now() - interval ''1 hour'')', current_setting('t010.ta'), current_setting('t010.st1'))),
    ('auth_token',  format('insert into auth_token (tenant_id, purpose, email, token_hash, created_at, expires_at) values (%L, ''staff_invitation'', ''x@y.test'', repeat(''b'', 64), now(), now() - interval ''1 hour'')', current_setting('t010.ta'))),
    ('claim_token', format('insert into claim_token (tenant_id, business_id, token_hash, created_at, expires_at) values (%L, %L, repeat(''c'', 64), now(), now() - interval ''1 hour'')', current_setting('t010.ta'), current_setting('t010.biz_e')))
  ) as v(tbl, stmt)
  loop
    msg := null;
    begin execute c.stmt; exception when check_violation then msg := sqlerrm; end;
    if msg is null or msg not like '%expiry_after%' then
      raise exception 'FAIL [C2] % accepted an expiry that is not after creation: %', c.tbl, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [C2] % refuses an expiry that is not after creation', c.tbl;
  end loop;
end $t$;

do $t$
declare msg text;
begin
  begin
    insert into claim_token (tenant_id, business_id, token_hash, expires_at)
    values (current_setting('t010.tb')::uuid, current_setting('t010.biz_b')::uuid, repeat('d', 64), now() + interval '1 hour');
  exception when unique_violation then msg := sqlerrm; end;
  if msg is null then raise exception 'FAIL [C3] a second open claim token for one business was accepted'; end if;
  raise notice 'pass  [C3] a business cannot hold two open claim tokens';
  msg := null;
  begin
    insert into auth_token (tenant_id, purpose, account_id, email, token_hash, expires_at)
    values (current_setting('t010.ta')::uuid, 'email_verification', current_setting('t010.acc_unv')::uuid, 'unv@s010.test', repeat('e', 64), now() + interval '1 hour');
  exception when unique_violation then msg := sqlerrm; end;
  if msg is null then raise exception 'FAIL [C3] a second open verification token for one account was accepted'; end if;
  raise notice 'pass  [C3] an account cannot hold two open tokens for one purpose';
end $t$;
select pg_temp.s010_true(
  exists (select 1 from pg_indexes where tablename = 'app_session' and indexdef like '%(expires_at)%')
  and exists (select 1 from pg_indexes where tablename = 'login_attempt' and indexdef like '%(attempted_at)%'),
  '[C4] app_session(expires_at) and login_attempt(attempted_at) are indexed');

-- ===========================================================================
-- session_create: identity comes from the verified context the app set, never a parameter
-- ===========================================================================
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_auth;
select count(*) as n, coalesce(max(session_id::text), '') as sid from session_create(:'ta'::uuid, :'h_staff', '10.1.0.1', 'agent') \gset sc1_
reset role;
select pg_temp.s010_true(:'sc1_n' = '1'
  and exists (select 1 from app_session where tenant_id = :'ta'::uuid and token_hash = :'h_staff' and actor_type = 'staff'
                and staff_id = :'st1'::uuid and account_id is null and revoked_at is null and expires_at > now() + interval '7 hours'),
  '[SC1] session_create issued a staff session for the context actor');
select pg_temp.s010_true(
  (select failed_logins = 0 and locked_until is null and last_login_at is not null from staff_user where id = :'st1'::uuid),
  '[SC1] session_create reset the staff sign-in counters');
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.login_succeeded'
            and actor_type = 'staff' and actor_id = :'st1'::uuid and entity_type = 'staff_user' and entity_id = :'st1'::uuid
            and after->>'session_id' = :'sc1_sid'),
  '[SC1] session_create wrote auth.login_succeeded as that staff member, naming the session, in the same transaction');
select pg_temp.s010_true(
  not exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_created'),
  '[SC1] and the application no longer needs a second, separate audit row for the sign-in');

select set_config('app.actor_type', 'business', false), set_config('app.staff_id', '', false), set_config('app.account_id', :'acc_ok', false);
set role portico_auth;
select count(*) as n, coalesce(max(session_id::text), '') as sid from session_create(:'ta'::uuid, :'h_biz', null, null) \gset sc2_
reset role;
select pg_temp.s010_true(:'sc2_n' = '1'
  and exists (select 1 from app_session where tenant_id = :'ta'::uuid and token_hash = :'h_biz' and actor_type = 'business'
                and account_id = :'acc_ok'::uuid and staff_id is null),
  '[SC2] session_create issued a business session for the context actor');
select pg_temp.s010_true(
  (select failed_logins = 0 and last_login_at is not null from business_account where id = :'acc_ok'::uuid),
  '[SC2] session_create reset the business sign-in counters');
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.login_succeeded'
            and actor_type = 'business' and actor_id = :'acc_ok'::uuid and entity_type = 'business_account'
            and after->>'session_id' = :'sc2_sid'),
  '[SC2] session_create wrote auth.login_succeeded as that business actor, naming the session');

-- Refusals, by exact message. The context is the ONLY identity input.
set role portico_auth;
do $t$
declare c record; msg text;
  ta text := current_setting('t010.ta'); good text := current_setting('t010.h_refuse');
begin
  for c in select * from (values
    ('no actor',                        '',         '',                             '',                              ta, good,      'not_authenticated'),
    ('staff actor without a staff id',  'staff',    '',                             '',                              ta, good,      'not_authenticated'),
    ('suspended staff',                 'staff',    current_setting('t010.st2'),    '',                              ta, good,      'not_authenticated'),
    ('another tenant''s staff id',      'staff',    current_setting('t010.stb'),    '',                              ta, good,      'not_authenticated'),
    ('LOCKED staff',                    'staff',    current_setting('t010.stl'),    '',                              ta, good,      'not_authenticated'),
    ('business actor without account',  'business', '',                             '',                              ta, good,      'not_authenticated'),
    ('unverified business account',     'business', '',                             current_setting('t010.acc_unv'), ta, good,      'not_authenticated'),
    ('suspended business account',      'business', '',                             current_setting('t010.acc_sus'), ta, good,      'not_authenticated'),
    ('another tenant''s account',       'business', '',                             current_setting('t010.acc_b'),   ta, good,      'not_authenticated'),
    ('LOCKED business account',         'business', '',                             current_setting('t010.acc_acl'), ta, good,      'not_authenticated'),
    ('a foreign tenant argument',       'staff',    current_setting('t010.st1'),    '',                              gen_random_uuid()::text, good, 'tenant_mismatch'),
    ('a token hash that is not hex',    'staff',    current_setting('t010.st1'),    '',                              ta, 'NOT-HEX', 'session_token_invalid')
  ) as v(label, actor, staff, acct, tenant, hash, expected)
  loop
    perform set_config('app.actor_type', c.actor, false);
    perform set_config('app.staff_id', c.staff, false);
    perform set_config('app.account_id', c.acct, false);
    msg := null;
    begin execute format('select 1 from session_create(%L::uuid, %L, null, null)', c.tenant, c.hash);
    exception when others then msg := sqlerrm; end;
    if msg is distinct from c.expected then
      raise exception 'FAIL [SC3] session_create refuses %: expected %, got %', c.label, c.expected, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [SC3] session_create refuses %', c.label;
  end loop;
  perform set_config('app.actor_type', '', false);
  perform set_config('app.staff_id', '', false);
  perform set_config('app.account_id', '', false);
end $t$;
reset role;
select pg_temp.s010_true(not exists (select 1 from app_session where token_hash = :'h_refuse'),
  '[SC3] none of the refusals created a session');

-- A fresh sign-in revokes the session the browser presented, and only within the tenant.
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_rep0', now() + interval '1 hour');
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_auth;
select count(*) as n from session_create(:'ta'::uuid, :'h_rep1', null, null, :'h_rep0') \gset sc4_
select count(*) as n from session_create(:'ta'::uuid, :'h_rep2', null, null, :'h_staffb') \gset sc5_
reset role;
select pg_temp.s010_true(:'sc4_n' = '1'
  and (select revoked_at is not null from app_session where token_hash = :'h_rep0')
  and (select revoked_at is null from app_session where token_hash = :'h_rep1'),
  '[SC4] a fresh sign-in revokes the session that was presented and issues a new one');
select pg_temp.s010_true(:'sc5_n' = '1' and (select revoked_at is null from app_session where token_hash = :'h_staffb'),
  '[SC4] presenting another tenant''s session token revokes nothing');
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_revoked'
     and entity_id = (select id from app_session where token_hash = :'h_rep0') and after->>'reason' = 'replaced_by_sign_in'),
  '[SC4] a session replaced by a sign-in is audited as revoked, once');

-- ... and the presented session must be THIS person's: a SAME-TENANT session of a different person is not revoked
-- by presenting its token (a business context cannot revoke a staff session either).
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'ta'::uuid, 'staff', :'stv'::uuid, encode(digest('h-other-' || :'slug', 'sha256'), 'hex'), now() + interval '1 hour');
set role portico_auth;
select count(*) as n from session_create(:'ta'::uuid, :'h_rep3', null, null, encode(digest('h-other-' || :'slug', 'sha256'), 'hex')) \gset sc6_
reset role;
select pg_temp.s010_true(:'sc6_n' = '1'
  and (select revoked_at is null from app_session where token_hash = encode(digest('h-other-' || :'slug', 'sha256'), 'hex'))
  and not exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_revoked'
                    and entity_id = (select id from app_session where token_hash = encode(digest('h-other-' || :'slug', 'sha256'), 'hex'))),
  '[SC6] presenting another person''s session (same tenant) revokes nothing, and writes no revocation audit');
select set_config('app.actor_type', 'business', false), set_config('app.staff_id', '', false), set_config('app.account_id', :'acc_ok', false);
set role portico_auth;
select count(*) as n from session_create(:'ta'::uuid, :'h_rep4', null, null, :'h_rep1') \gset sc7_
reset role;
select pg_temp.s010_true(:'sc7_n' = '1' and (select revoked_at is null from app_session where token_hash = :'h_rep1'),
  '[SC7] a business sign-in cannot revoke a staff session by presenting its token');
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false), set_config('app.account_id', '', false);

-- ===========================================================================
-- session_validate / session_revoke (no actor: this is the middleware, before anyone is established)
-- ===========================================================================
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.account_id', '', false);
insert into app_session (tenant_id, actor_type, staff_id, token_hash, issued_at, expires_at, last_seen_at)
values (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_sess_exp',  now() - interval '9 hours', now() - interval '1 minute', now()),
       (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_sess_idle', now() - interval '2 hours', now() + interval '1 hour',   now() - interval '31 minutes');
set role portico_app;
select count(*) as n, coalesce(max(staff_role), '') as r, coalesce(max(display_name), '') as d, coalesce(max(actor_type), '') as a
from session_validate(:'ta'::uuid, :'h_staff') \gset v1_
select count(*) as n, coalesce(max(actor_type), '') as a, coalesce(max(account_id::text), '') as acct, coalesce(max(display_name), '') as d
from session_validate(:'ta'::uuid, :'h_biz') \gset v2_
select count(*) as n from session_validate(:'ta'::uuid, encode(digest('unknown', 'sha256'), 'hex')) \gset v3_
select count(*) as n from session_validate(:'ta'::uuid, :'h_sess_exp') \gset v4_
select count(*) as n from session_validate(:'ta'::uuid, :'h_sess_idle') \gset v5_
select count(*) as n from session_validate(:'ta'::uuid, :'h_staffb') \gset v6_
reset role;
select pg_temp.s010_true(:'v1_n' = '1' and :'v1_r' = 'staff_reviewer' and :'v1_d' = 'Staff One' and :'v1_a' = 'staff',
  '[SV1] session_validate returns the staff actor with the role and name read from the database');
select pg_temp.s010_true(:'v2_n' = '1' and :'v2_a' = 'business' and :'v2_acct' = :'acc_ok' and :'v2_d' = 'ok@s010.test',
  '[SV2] session_validate returns the business actor');
select pg_temp.s010_true(:'v3_n' = '0', '[SV3] an unknown token validates to nothing');
select pg_temp.s010_true(:'v4_n' = '0', '[SV4] a session past its absolute lifetime validates to nothing');
select pg_temp.s010_true(:'v5_n' = '0', '[SV5] a session idle for more than 30 minutes validates to nothing');
select pg_temp.s010_true(:'v6_n' = '0', '[SV6] another tenant''s session token validates to nothing here');

-- The person must still be allowed in: suspension and demotion take effect on the next request.
update staff_user set status = 'suspended' where id = :'st1'::uuid;
update business_account set status = 'suspended' where id = :'acc_ok'::uuid;
set role portico_app;
select count(*) as n from session_validate(:'ta'::uuid, :'h_staff') \gset v7_
select count(*) as n from session_validate(:'ta'::uuid, :'h_biz') \gset v8_
reset role;
update staff_user set status = 'active' where id = :'st1'::uuid;
update business_account set status = 'active' where id = :'acc_ok'::uuid;
select pg_temp.s010_true(:'v7_n' = '0' and :'v8_n' = '0', '[SV7] suspending the person ends their sessions at once');
update staff_user set role = 'staff_admin' where id = :'st1'::uuid;
set role portico_app;
select max(staff_role) as r from session_validate(:'ta'::uuid, :'h_staff') \gset v9_
reset role;
select pg_temp.s010_true(:'v9_r' = 'staff_admin', '[SV8] a role change shows on the very next validation (the cookie carries no role)');

-- A password change ends every older session, and a session issued after it is fine.
insert into app_session (tenant_id, actor_type, staff_id, token_hash, issued_at, expires_at)
values (:'ta'::uuid, 'staff', :'stv'::uuid, :'h_pw1', now() - interval '1 hour', now() + interval '1 hour');
update staff_user set password_changed_at = now() where id = :'stv'::uuid;
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'ta'::uuid, 'staff', :'stv'::uuid, :'h_pw2', now() + interval '1 hour');
set role portico_app;
select count(*) as n from session_validate(:'ta'::uuid, :'h_pw1') \gset pw1_
select count(*) as n from session_validate(:'ta'::uuid, :'h_pw2') \gset pw2_
reset role;
select pg_temp.s010_true(:'pw1_n' = '0', '[SV9] a session issued before the last password change validates to nothing');
select pg_temp.s010_true(:'pw2_n' = '1', '[SV9] a session issued after the password change validates');

-- Idle refresh: last_seen_at moves forward when it is more than a minute old, and not before.
update app_session set last_seen_at = now() - interval '10 minutes' where token_hash = :'h_biz';
set role portico_app;
select count(*) as n from session_validate(:'ta'::uuid, :'h_biz') \gset idle1_
reset role;
select pg_temp.s010_true(:'idle1_n' = '1' and (select last_seen_at > now() - interval '1 minute' from app_session where token_hash = :'h_biz'),
  '[SV10] a validation refreshes a stale last_seen_at');
update app_session set last_seen_at = now() - interval '10 seconds' where token_hash = :'h_biz';
select last_seen_at as before_fresh from app_session where token_hash = :'h_biz' \gset
set role portico_app;
select count(*) as n from session_validate(:'ta'::uuid, :'h_biz') \gset idle2_
reset role;
select pg_temp.s010_true(:'idle2_n' = '1' and (select last_seen_at = :'before_fresh'::timestamptz from app_session where token_hash = :'h_biz'),
  '[SV11] a validation within a minute of the last one writes nothing');

-- ===========================================================================
-- session_revoke / session_revoke_all
-- ===========================================================================
-- The context is the logged-in actor (the logout request: the middleware set it from the very session being revoked).
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_app;
select session_revoke(:'ta'::uuid, :'h_staff') as r1 \gset
select session_revoke(:'ta'::uuid, :'h_staff') as r2 \gset
select count(*) as n from session_validate(:'ta'::uuid, :'h_staff') \gset v10_
select session_revoke(:'ta'::uuid, :'h_staffb') as r3 \gset
-- Same tenant, a DIFFERENT person's session (stv's h_pw2): not revocable by presenting its token.
select session_revoke(:'ta'::uuid, :'h_pw2') as r4 \gset
reset role;
select set_config('app.actor_type', 'business', false), set_config('app.staff_id', '', false), set_config('app.account_id', :'acc_ok', false);
set role portico_app;
select session_revoke(:'ta'::uuid, :'h_pw2') as r5 \gset
reset role;
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
set role portico_app;
select session_revoke(:'ta'::uuid, :'h_pw2') as r6 \gset
reset role;
select pg_temp.s010_true(:'r4' = 'f' and :'r5' = 'f' and :'r6' = 'f' and (select revoked_at is null from app_session where token_hash = :'h_pw2')
  and not exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_revoked'
                    and entity_id = (select id from app_session where token_hash = :'h_pw2')),
  '[SR2] session_revoke revokes only the context actor''s own session: another person''s, a business context''s and an anonymous caller''s attempts revoke nothing and audit nothing');
select pg_temp.s010_true(:'r1' = 't' and :'r2' = 'f' and :'v10_n' = '0',
  '[SR1] session_revoke revokes once, is idempotent, and the revoked cookie validates to nothing');
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_revoked'
     and entity_id = (select id from app_session where token_hash = :'h_staff')),
  '[SR1] the revocation was audited exactly once, in the same transaction');
select pg_temp.s010_true(:'r3' = 'f' and (select revoked_at is null from app_session where token_hash = :'h_staffb'),
  '[SR2] session_revoke cannot revoke another tenant''s session');

-- "Sign out everywhere" takes the actor from the context, and can spare the session in use.
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_x1', now() + interval '1 hour'),
       (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_x2', now() + interval '1 hour'),
       (:'ta'::uuid, 'staff', :'stv'::uuid, :'h_xv', now() + interval '1 hour');
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_app;
select session_revoke_all(:'ta'::uuid, :'h_x1') as ra1 \gset
select session_revoke_all(:'ta'::uuid) as ra2 \gset
reset role;
select pg_temp.s010_true(:'ra1'::bigint >= 3
  and (select count(*) = 0 from app_session where staff_id = :'st1'::uuid and revoked_at is null and token_hash <> :'h_x1' and tenant_id = :'ta'::uuid)
  and (select revoked_at is null from app_session where token_hash = :'h_xv'),
  '[SR3] session_revoke_all revokes the context staff member''s other sessions and nobody else''s');
select pg_temp.s010_true(:'ra2' = '1' and (select revoked_at is not null from app_session where token_hash = :'h_x1'),
  '[SR3] without an exception it revokes the rest, and reports how many');
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
do $t$ declare msg text; begin
  set role portico_app;
  begin perform session_revoke_all(current_setting('t010.ta')::uuid);
  exception when others then msg := sqlerrm; end;
  reset role;
  if msg is distinct from 'not_authenticated' then raise exception 'FAIL [SR4] no actor: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [SR4] session_revoke_all refuses a caller with no actor in the context';
end $t$;
select pg_temp.s010_true(
  exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_revoked' and after->>'scope' = 'all'),
  '[SR5] session_revoke_all audited the sign-out-everywhere');
select set_config('app.actor_type', 'business', false), set_config('app.account_id', :'acc_ok', false);
set role portico_app;
select session_revoke_all(:'ta'::uuid) as rab \gset
reset role;
select pg_temp.s010_true(:'rab'::bigint >= 1 and (select revoked_at is not null from app_session where token_hash = :'h_biz')
  and not exists (select 1 from app_session where account_id = :'acc_ok'::uuid and revoked_at is null)
  and (select count(*) from app_session where token_hash = :'h_staffb' and revoked_at is null) = 1,
  '[SR6] session_revoke_all for a business actor revokes every session of that account and nobody else''s');
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);

-- ===========================================================================
-- business sign-in lock and lockout
-- ===========================================================================
select pg_temp.s010_true(
  exists (select 1 from pg_proc where oid = 'begin_business_login(uuid,citext)'::regprocedure and 'lock_timeout=3s' = any (proconfig)),
  '[BL1] begin_business_login waits at most 3 s for the per-account lock');
set role portico_auth;
begin;
select begin_business_login(:'ta'::uuid, 'Lock@S010.test');
select count(*) as held from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() \gset
commit;
select count(*) as after from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() \gset
reset role;
select pg_temp.s010_true(:'held' = '1' and :'after' = '0',
  '[BL2] begin_business_login holds an advisory lock until the transaction ends');

update business_account set failed_logins = 9 where id = :'acc_lock'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'business', 'lock@s010.test', false, null) from generate_series(1, 9);
select coalesce(record_business_login_failure(:'ta'::uuid, :'acc_lock'::uuid)::text, 'none') as f9 \gset
reset role;
select pg_temp.s010_true(:'f9' = 'none' and (select locked_until is null and failed_logins = 10 from business_account where id = :'acc_lock'::uuid),
  '[BL3] failed_logins 10 with only 9 window failures does not lock');
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'business', 'lock@s010.test', false, null);
select record_business_login_failure(:'ta'::uuid, :'acc_lock'::uuid) as f10 \gset
reset role;
select pg_temp.s010_true((select locked_until > now() + interval '14 minutes' from business_account where id = :'acc_lock'::uuid)
  and :'f10'::timestamptz = (select locked_until from business_account where id = :'acc_lock'::uuid),
  '[BL4] the tenth window failure locks for 15 minutes and returns the persisted time');
set role portico_auth;
select coalesce(record_business_login_failure(:'ta'::uuid, :'acc_b'::uuid)::text, 'none') as fb \gset
reset role;
select pg_temp.s010_true(:'fb' = 'none' and (select failed_logins = 0 and locked_until is null from business_account where id = :'acc_b'::uuid),
  '[BL5] another tenant''s account is untouched');
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'business', 'nine@s010.test', false, null) from generate_series(1, 10);
select coalesce(record_business_login_failure(:'ta'::uuid, :'acc_nine'::uuid)::text, 'none') as n9 \gset
reset role;
select pg_temp.s010_true(:'n9' = 'none' and (select failed_logins = 9 and locked_until is null from business_account where id = :'acc_nine'::uuid),
  '[BL6] failed_logins 9 with 10 window failures does not lock');
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'business', 'nine@s010.test', false, null);
select record_business_login_failure(:'ta'::uuid, :'acc_nine'::uuid);
reset role;
select pg_temp.s010_true((select locked_until > now() + interval '14 minutes' from business_account where id = :'acc_nine'::uuid),
  '[BL7] the next failure, making it 10 consecutive, locks');

-- ===========================================================================
-- claim_invitation: issue (staff reviewer or above, from the context), consume, register, claim
-- ===========================================================================
set role portico_auth;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('an anonymous caller',          '',         '',                           current_setting('t010.biz_a'), 'not_authenticated'),
    ('a business actor',             'business', '',                           current_setting('t010.biz_a'), 'not_authenticated'),
    ('staff without a staff id',     'staff',    '',                           current_setting('t010.biz_a'), 'not_authenticated'),
    ('a staff VIEWER',               'staff',    current_setting('t010.stv'),  current_setting('t010.biz_a'), 'insufficient_role'),
    ('suspended staff',              'staff',    current_setting('t010.st2'),  current_setting('t010.biz_a'), 'not_authenticated'),
    ('another tenant''s staff id',   'staff',    current_setting('t010.stb'),  current_setting('t010.biz_a'), 'not_authenticated'),
    ('a business that is claimed',   'staff',    current_setting('t010.st1'),  current_setting('t010.biz_c'), 'claim_not_available'),
    ('another tenant''s business',   'staff',    current_setting('t010.st1'),  current_setting('t010.biz_b'), 'claim_not_available')
  ) as v(label, actor, staff, biz, expected)
  loop
    perform set_config('app.actor_type', c.actor, false);
    perform set_config('app.staff_id', c.staff, false);
    msg := null;
    begin execute format('select 1 from token_issue(%L::uuid, ''claim_invitation'', %L, %L::uuid, null)',
                         current_setting('t010.ta'), current_setting('t010.h_tok1'), c.biz);
    exception when others then msg := sqlerrm; end;
    if msg is distinct from c.expected then
      raise exception 'FAIL [TI1] token_issue(claim_invitation) refuses %: expected %, got %', c.label, c.expected, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [TI1] token_issue(claim_invitation) refuses %', c.label;
  end loop;
  perform set_config('app.actor_type', '', false);
  perform set_config('app.staff_id', '', false);
end $t$;
reset role;
select pg_temp.s010_true(not exists (select 1 from claim_token where token_hash = :'h_tok1'), '[TI1] none of the refusals stored a token');

select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_auth;
select count(*) as n, coalesce(max(email::text), '') as e from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok1', :'biz_a'::uuid, null) \gset ti2_
reset role;
select pg_temp.s010_true(:'ti2_n' = '1' and :'ti2_e' = 'owner-a@s010.test',
  '[TI2] staff issued a claim invitation and the function returned the recipient address');
select pg_temp.s010_true(
  (select count(*) = 1 and bool_and(expires_at > now() + interval '23 hours') and bool_and(recipient_email = 'owner-a@s010.test')
   from claim_token where token_hash = :'h_tok1' and tenant_id = :'ta'::uuid and consumed_at is null),
  '[TI2] the token is stored hashed, for 24 hours, bound to the recipient email it was issued for');
select pg_temp.s010_true(
  exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'claim.invited' and entity_id = :'biz_a'::uuid
            and after->>'invited_by_staff_id' = :'st1' and after::text not like '%owner-a@%'),
  '[TI2] token_issue audited the invitation (by staff id, recipient hashed) in the same transaction');
set role portico_auth;
select count(*) as n from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok2', :'biz_a'::uuid, null) \gset ti3_
reset role;
select pg_temp.s010_true(:'ti3_n' = '1'
  and (select consumed_at is not null from claim_token where token_hash = :'h_tok1')
  and (select consumed_at is null from claim_token where token_hash = :'h_tok2')
  and (select count(*) = 1 from claim_token where business_id = :'biz_a'::uuid and consumed_at is null),
  '[TI3] a new invitation retires the previous one: exactly one open token per business');
do $t$ declare msg text; begin
  set role portico_auth;
  begin perform * from token_issue(current_setting('t010.ta')::uuid, 'claim_invitation', 'NOT-HEX', current_setting('t010.biz_a')::uuid, null);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_hash_invalid' then raise exception 'FAIL [TI4] bad hash: %', coalesce(msg, '(accepted)'); end if;
  msg := null;
  begin perform * from token_issue(current_setting('t010.ta')::uuid, 'password_reset', current_setting('t010.h_refuse'), null, null);
  exception when others then msg := sqlerrm; end;
  reset role;
  if msg is distinct from 'token_purpose_invalid' then raise exception 'FAIL [TI4] bad purpose: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [TI4] token_issue refuses a malformed hash and an unknown purpose';
end $t$;

-- Email verification resend: anonymous, silent about whether an account exists, retires the open token.
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
set role portico_auth;
select count(*) as n from token_issue(:'ta'::uuid, 'email_verification', :'h_rv1', null, 'unv@s010.test') \gset ev1_
select count(*) as n from token_issue(:'ta'::uuid, 'email_verification', encode(digest('h-rv2-' || :'slug', 'sha256'), 'hex'), null, 'nobody@s010.test') \gset ev2_
select count(*) as n from token_issue(:'ta'::uuid, 'email_verification', encode(digest('h-rv3-' || :'slug', 'sha256'), 'hex'), null, 'sus@s010.test') \gset ev3_
reset role;
select pg_temp.s010_true(:'ev1_n' = '1' and :'ev2_n' = '0' and :'ev3_n' = '0',
  '[TI5] an email verification is issued only for a pending, unverified account, and returns nothing otherwise');
select pg_temp.s010_true(
  (select consumed_at is not null from auth_token where token_hash = :'h_ver')
  and (select consumed_at is null from auth_token where token_hash = :'h_rv1')
  and exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.email_verification_sent' and entity_id = :'acc_unv'::uuid),
  '[TI5] the resend retired the earlier verification token and was audited');

-- Two more invitations for the cases below, issued by staff.
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_auth;
select count(*) as n from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok_e', :'biz_e'::uuid, null) \gset te_
select count(*) as n from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok_f', :'biz_f'::uuid, null) \gset tf_
reset role;
select pg_temp.s010_true(:'te_n' = '1' and :'tf_n' = '1'
  and (select recipient_email = 'owner-e@s010.test' from claim_token where token_hash = :'h_tok_e')
  and (select recipient_email = 'owner-f@s010.test' from claim_token where token_hash = :'h_tok_f'),
  '[TI6] each invitation carries its own business''s contact email');
-- Change F's address WITHOUT the trigger, so only the recipient comparison stands in the way.
set session_replication_role = replica;
update business set contact_email = 'changed-f@s010.test' where id = :'biz_f'::uuid;
set session_replication_role = origin;
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);

-- token_consume
set role portico_auth;
select count(*) as n, coalesce(max(legal_name), '') as l, coalesce(bool_or(account_exists)::text, '') as ae
from token_consume(:'ta'::uuid, 'claim_invitation', :'h_tok2', false) \gset tc1_
reset role;
select pg_temp.s010_true(:'tc1_n' = '1' and :'tc1_l' = 'Claim Co A' and :'tc1_ae' = 'false'
  and (select consumed_at is null from claim_token where token_hash = :'h_tok2'),
  '[TC1] token_consume(consume = false) confirms the business without burning the token');
set role portico_auth;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('an unknown token',                        encode(digest('nope', 'sha256'), 'hex')),
    ('an expired token',                        current_setting('t010.h_tok_exp')),
    ('another tenant''s token',                 current_setting('t010.h_tok_b')),
    ('a token whose business is claimed',       current_setting('t010.h_tok_c')),
    ('a retired token',                         current_setting('t010.h_tok1')),
    ('a token whose recipient is no longer the business''s email', current_setting('t010.h_tok_f')),
    ('a token with no recorded recipient',      current_setting('t010.h_tok_g'))
  ) as v(label, hash)
  loop
    msg := null;
    begin perform * from token_consume(current_setting('t010.ta')::uuid, 'claim_invitation', c.hash, false);
    exception when others then msg := sqlerrm; end;
    if msg is distinct from 'token_invalid' then
      raise exception 'FAIL [TC2] token_consume refuses %: expected token_invalid, got %', c.label, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [TC2] token_consume refuses % with the same error as every other bad token', c.label;
  end loop;
end $t$;
reset role;

-- Changing a business's contact email burns its outstanding claim tokens (the trigger). The session
-- tenant is set (as it always is in the application) so the definer function's own policy admits the update.
update business set contact_email = 'changed-e@s010.test' where id = :'biz_e'::uuid;
select pg_temp.s010_true((select consumed_at is not null from claim_token where token_hash = :'h_tok_e'),
  '[TC3] changing the contact email burned the outstanding claim token');
set role portico_auth;
do $t$ declare msg text; begin
  begin perform * from token_consume(current_setting('t010.ta')::uuid, 'claim_invitation', current_setting('t010.h_tok_e'), false);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_invalid' then raise exception 'FAIL [TC3] the old link after an email change: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [TC3] the old link after an email change is refused';
end $t$;
reset role;

-- register_business_account: only through a valid, address-matching token; verified, active; token left for claim_business.
set role portico_auth;
select register_business_account(:'ta'::uuid, :'h_tok2', '$argon2id$v=19$fake') as new_acc \gset
reset role;
select pg_temp.s010_true(
  exists (select 1 from business_account where id = :'new_acc'::uuid and tenant_id = :'ta'::uuid and email = 'owner-a@s010.test'
            and status = 'active' and email_verified_at is not null and password_hash like '$argon2id$%' and password_changed_at is not null)
  and (select consumed_at is null from claim_token where token_hash = :'h_tok2'),
  '[RA1] register_business_account created a verified account for the invited email and left the token for claim_business');
select pg_temp.s010_true(
  exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'business_account.created' and entity_id = :'new_acc'::uuid),
  '[RA1] register_business_account audited the account creation in the same transaction');
set role portico_auth;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('the same token again (account exists)', current_setting('t010.h_tok2'),    '$argon2id$v=19$fake', 'account_exists'),
    ('a password hash that is not argon2id',  current_setting('t010.h_tok2'),    'plain',               'password_hash_invalid'),
    ('an expired token',                      current_setting('t010.h_tok_exp'), '$argon2id$v=19$fake', 'token_invalid'),
    ('another tenant''s token',               current_setting('t010.h_tok_b'),   '$argon2id$v=19$fake', 'token_invalid'),
    ('a token whose recipient changed',       current_setting('t010.h_tok_f'),   '$argon2id$v=19$fake', 'token_invalid'),
    ('a token with no recorded recipient',    current_setting('t010.h_tok_g'),   '$argon2id$v=19$fake', 'token_invalid')
  ) as v(label, hash, pw, expected)
  loop
    msg := null;
    begin perform register_business_account(current_setting('t010.ta')::uuid, c.hash, c.pw);
    exception when others then msg := sqlerrm; end;
    if msg is distinct from c.expected then
      raise exception 'FAIL [RA2] register_business_account refuses %: expected %, got %', c.label, c.expected, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [RA2] register_business_account refuses %', c.label;
  end loop;
end $t$;
reset role;

-- The leaked link: a valid invitation for A2 in the hands of ANOTHER verified, signed-in account.
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_auth;
select count(*) as n from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok_leak', :'biz_a2'::uuid, null) \gset tl_
reset role;
select set_config('app.actor_type', 'business', false), set_config('app.staff_id', '', false), set_config('app.account_id', :'acc_ok', false);
do $t$ declare msg text; begin
  set role portico_auth;
  begin perform * from claim_business(current_setting('t010.ta')::uuid, current_setting('t010.h_tok_leak'));
  exception when others then msg := sqlerrm; end;
  reset role;
  if msg is distinct from 'claim_token_invalid' then raise exception 'FAIL [LK1] leaked link in another account''s hands: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [LK1] a leaked link is refused for a signed-in account that is not the invited address';
end $t$;
select pg_temp.s010_true(
  (select consumed_at is null from claim_token where token_hash = :'h_tok_leak')
  and (select account_id is null from business where id = :'biz_a2'::uuid),
  '[LK1] the refusal burned nothing and bound nothing');

-- End to end: the account created above claims the business it was invited for.
select set_config('app.actor_type', 'business', false), set_config('app.account_id', :'new_acc', false);
set role portico_auth;
select count(*) as n from claim_business(:'ta'::uuid, :'h_tok2') \gset cl_
reset role;
select pg_temp.s010_true(:'cl_n' = '1'
  and (select account_id = :'new_acc'::uuid from business where id = :'biz_a'::uuid)
  and (select consumed_at is not null from claim_token where token_hash = :'h_tok2'),
  '[RA3] claim_business bound the invited account and burned the token');
select pg_temp.s010_true(
  exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'claim.consumed' and actor_id = :'new_acc'::uuid and actor_type = 'business'),
  '[RA3] claim_business audited the account as the actor');

-- Email verification consumption, with the token the resend issued.
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
set role portico_auth;
select count(*) as n from token_consume(:'ta'::uuid, 'email_verification', :'h_rv1', true) \gset ev_
reset role;
select pg_temp.s010_true(:'ev_n' = '1'
  and (select status = 'active' and email_verified_at is not null from business_account where id = :'acc_unv'::uuid)
  and (select consumed_at is not null from auth_token where token_hash = :'h_rv1'),
  '[TV1] consuming an email verification token verifies and activates the account');
set role portico_auth;
do $t$ declare msg text; begin
  begin perform * from token_consume(current_setting('t010.ta')::uuid, 'email_verification', current_setting('t010.h_rv1'), true);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_invalid' then raise exception 'FAIL [TV2] reuse: %', coalesce(msg, '(accepted)'); end if;
  msg := null;
  begin perform * from token_consume(current_setting('t010.ta')::uuid, 'password_reset', current_setting('t010.h_rv1'), true);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_purpose_invalid' then raise exception 'FAIL [TV2] purpose: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [TV2] a verification token cannot be reused, and an unknown purpose is refused';
end $t$;
reset role;

-- ===========================================================================
-- Every function refuses a tenant that is not the session's, as the login role that may execute it
-- ===========================================================================
set role portico_auth;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('session_create',                'select 1 from session_create(%L::uuid, repeat(''a'', 64), null, null)'),
    ('session_validate',              'select 1 from session_validate(%L::uuid, ''x'')'),
    ('session_revoke',                'select session_revoke(%L::uuid, ''x'')'),
    ('session_revoke_all',            'select session_revoke_all(%L::uuid)'),
    ('begin_business_login',          'select begin_business_login(%L::uuid, ''x@y.test'')'),
    ('record_business_login_failure', 'select record_business_login_failure(%L::uuid, gen_random_uuid())'),
    ('token_issue',                   'select 1 from token_issue(%L::uuid, ''claim_invitation'', repeat(''a'', 64), null, null)'),
    ('token_consume',                 'select 1 from token_consume(%L::uuid, ''claim_invitation'', ''x'', false)'),
    ('register_business_account',     'select register_business_account(%L::uuid, ''x'', ''x'')'),
    ('claim_business',                'select 1 from claim_business(%L::uuid, ''x'')')
  ) as v(fn, stmt)
  loop
    msg := null;
    -- Each function is called as the role that is allowed to execute it (otherwise the refusal would be a privilege error).
    execute format('set role %I', case when c.fn in ('session_validate', 'session_revoke', 'session_revoke_all') then 'portico_app' else 'portico_auth' end);
    begin execute format(c.stmt, gen_random_uuid()::text);
    exception when sqlstate '42501' then msg := sqlerrm; end;
    reset role;
    if msg is distinct from 'tenant_mismatch' then
      raise exception 'FAIL [TM] % with a foreign tenant: expected tenant_mismatch, got %', c.fn, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [TM] % refuses a foreign tenant with tenant_mismatch', c.fn;
  end loop;
end $t$;
reset role;

-- ===========================================================================
-- The walls of the definer policies 010 adds. Acting as portico_definer (NOLOGIN: only a superuser can)
-- with tenant A in the session, it reads, inserts and updates nothing of tenant B's, and every denial
-- has a tenant A control that succeeds, so a denial is the policy and not an empty table.
-- ===========================================================================
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.account_id', '', false);
set role portico_definer;
do $t$
declare t text; n bigint;
  ta uuid := current_setting('t010.ta')::uuid; tb uuid := current_setting('t010.tb')::uuid;
begin
  foreach t in array array['app_session', 'business_account', 'claim_token', 'auth_token'] loop
    execute format('select count(*) from %I where tenant_id = $1', t) into n using ta;
    if n = 0 then raise exception 'FAIL [W1] the definer sees no tenant A rows in % (a vacuous test)', t; end if;
    execute format('select count(*) from %I where tenant_id = $1', t) into n using tb;
    if n <> 0 then raise exception 'FAIL [W1] the definer read % tenant B row(s) from %', n, t; end if;
  end loop;
  raise notice 'pass  [W1] the definer reads tenant A and none of tenant B on app_session, business_account, claim_token and auth_token';
end $t$;

do $t$
declare c record; msg text;
  ta uuid := current_setting('t010.ta')::uuid; tb uuid := current_setting('t010.tb')::uuid;
  slug text := current_setting('t010.slug');
begin
  for c in select * from (values
    ('app_session',
      format('insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values (%L, ''staff'', %L, %L, now() + interval ''1 hour'')', tb, current_setting('t010.stb'), repeat('c', 64)),
      format('insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values (%L, ''staff'', %L, %L, now() + interval ''1 hour'')', ta, current_setting('t010.st2'), repeat('d', 64))),
    ('business_account',
      format('insert into business_account (tenant_id, email) values (%L, %L)', tb, 'w-b@' || slug || '.test'),
      format('insert into business_account (tenant_id, email) values (%L, %L)', ta, 'w-a@' || slug || '.test')),
    ('claim_token',
      format('insert into claim_token (tenant_id, business_id, token_hash, expires_at) values (%L, %L, %L, now() + interval ''1 hour'')', tb, current_setting('t010.biz_b'), repeat('e', 64)),
      format('insert into claim_token (tenant_id, business_id, token_hash, expires_at) values (%L, %L, %L, now() + interval ''1 hour'')', ta, current_setting('t010.biz_a'), repeat('f', 64))),
    ('auth_token',
      format('insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values (%L, ''staff_invitation'', ''x@y.test'', %L, now() + interval ''1 hour'')', tb, repeat('1', 64)),
      format('insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values (%L, ''staff_invitation'', ''x@y.test'', %L, now() + interval ''1 hour'')', ta, repeat('2', 64)))
  ) as v(tbl, other_tenant_sql, own_tenant_sql)
  loop
    msg := null;
    begin execute c.other_tenant_sql;
    exception
      when sqlstate '42501' then msg := sqlerrm;
      -- Anything else means the row got past the policy and tripped a later check (a unique index, a
      -- constraint): that is a failed wall, reported as one rather than as a script error.
      when others then msg := 'past the policy: ' || sqlerrm;
    end;
    if msg is null or msg not like '%row-level security%' then
      raise exception 'FAIL [W2] the definer inserted a tenant B row into %: %', c.tbl, coalesce(msg, '(accepted)');
    end if;
    execute c.own_tenant_sql;
    raise notice 'pass  [W2] the definer cannot insert a tenant B row into %, and can insert a tenant A row', c.tbl;
  end loop;
end $t$;
reset role;

-- Unfiltered UPDATEs with constant assignments: they read no column, so the table's SELECT policy is not
-- consulted and the UPDATE policy's own tenant wall is all that stands between the statement and tenant B.
select set_config('app.actor_type', '', false);
set role portico_definer;
update app_session      set last_seen_at = now();
update business_account set failed_logins = 7;
update auth_token       set consumed_at = now();
reset role;
select pg_temp.s010_true(
  (select count(*) > 0 and bool_and(last_seen_at is not null) from app_session where tenant_id = :'ta'::uuid)
  and (select last_seen_at is null from app_session where token_hash = :'h_staffb'),
  '[W3] an unfiltered UPDATE of app_session changed tenant A rows and left tenant B''s alone');
select pg_temp.s010_true(
  (select count(*) > 0 and bool_and(failed_logins = 7) from business_account where tenant_id = :'ta'::uuid)
  and (select failed_logins = 0 from business_account where id = :'acc_b'::uuid),
  '[W3] an unfiltered UPDATE of business_account changed tenant A rows and left tenant B''s alone');
select pg_temp.s010_true(
  (select count(*) > 0 and bool_and(consumed_at is not null) from auth_token where tenant_id = :'ta'::uuid)
  and (select count(*) > 0 and bool_and(consumed_at is null) from auth_token where tenant_id = :'tb'::uuid),
  '[W3] an unfiltered UPDATE of auth_token changed tenant A rows and left tenant B''s alone');

-- ===========================================================================
-- Round 2: audit completeness, attribution, the return shape the mailer needs, and the "same transaction" claim
-- ===========================================================================
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false),
       set_config('app.staff_id', '', false), set_config('app.account_id', '', false);

-- [AU1] auth.locked is written INSIDE record_business_login_failure, when the lock is newly set, and only then.
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.locked'
     and entity_type = 'business_account' and entity_id = :'acc_lock'::uuid and after ? 'locked_until'),
  '[AU1] the failure that newly locked the account wrote auth.locked once, inside the function');
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'business', 'lock@s010.test', false, null);
select record_business_login_failure(:'ta'::uuid, :'acc_lock'::uuid);
reset role;
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.locked' and entity_id = :'acc_lock'::uuid),
  '[AU1] a further failure while the account is already locked does not write a second auth.locked');

-- [LK] A failure recorded on an account that is ALREADY locked does not extend the lock (the sign-in path calls the
-- failure function on every rejection, locked included, so every rejection does the same database work), for both
-- the business function and 007's staff twin that 010 replaces; a lock newly set on a staff account is audited too.
update business_account set locked_until = now() + interval '5 minutes' where id = :'acc_acl'::uuid;
select locked_until as acl_before, failed_logins as acl_failed from business_account where id = :'acc_acl'::uuid \gset
update staff_user set locked_until = now() + interval '5 minutes', failed_logins = 20 where id = :'stl'::uuid;
select locked_until as stl_before from staff_user where id = :'stl'::uuid \gset
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'business', 'acl@s010.test', false, null) from generate_series(1, 12);
select record_business_login_failure(:'ta'::uuid, :'acc_acl'::uuid);
select record_login_attempt(:'ta'::uuid, 'staff', 'staffl@s010.test', false, null) from generate_series(1, 12);
select record_staff_login_failure(:'ta'::uuid, :'stl'::uuid);
reset role;
select pg_temp.s010_true(
  (select locked_until = :'acl_before'::timestamptz and failed_logins = :'acl_failed'::int from business_account where id = :'acc_acl'::uuid)
  and (select locked_until = :'stl_before'::timestamptz and failed_logins = 20 from staff_user where id = :'stl'::uuid)
  and not exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.locked'
                    and entity_id in (:'acc_acl'::uuid, :'stl'::uuid)),
  '[LK1] a failure recorded on an already-locked account (business and staff) leaves the lock as it was and audits nothing new');
update staff_user set locked_until = null, failed_logins = 0 where id = :'stv'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'staffv@s010.test', false, null) from generate_series(1, 10);
select record_staff_login_failure(:'ta'::uuid, :'stv'::uuid) from generate_series(1, 10);
reset role;
select pg_temp.s010_true(
  (select locked_until > now() + interval '14 minutes' from staff_user where id = :'stv'::uuid)
  and (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.locked'
         and entity_type = 'staff_user' and entity_id = :'stv'::uuid),
  '[LK2] the failure that newly locks a staff account audits auth.locked exactly once, inside record_staff_login_failure');

-- [AU2] auth.email_verified is written inside token_consume when an email_verification token is burned.
select pg_temp.s010_true(
  (select count(*) = 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.email_verified'
     and entity_type = 'business_account' and entity_id = :'acc_unv'::uuid),
  '[AU2] consuming the verification token wrote auth.email_verified, once, inside the function');

-- [TI] token_issue returns everything the mailer needs, from the row it locked: the token id, the expiry, the
-- address the token is bound to, and the legal name. The caller reads nothing else.
insert into business (tenant_id, legal_name, contact_email, source)
values (:'ta'::uuid, 'Claim Co H', 'owner-h@s010.test', 'migration');
select id::text as biz_h from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co H' \gset
select encode(digest('h-tokh-' || :'slug', 'sha256'), 'hex') as h_tok_h \gset
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_auth;
select token_id::text as tid, email::text as em, legal_name as ln, expires_at as ex from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok_h', :'biz_h'::uuid, null) \gset ti9_
reset role;
select pg_temp.s010_true(
  :'ti9_tid' = (select id::text from claim_token where token_hash = :'h_tok_h')
  and :'ti9_em' = 'owner-h@s010.test' and :'ti9_ln' = 'Claim Co H'
  and :'ti9_ex'::timestamptz = (select expires_at from claim_token where token_hash = :'h_tok_h'),
  '[TI9] token_issue returns the token id, expiry, bound address and legal name of the token it stored');
select pg_temp.s010_true(
  (select count(*) = 1 from pg_proc where proname = 'token_issue'
     and position('for update' in prosrc) between 1 and position('update claim_token c set consumed_at' in prosrc)),
  '[TI10] token_issue locks the business row BEFORE it retires the old token (lock order: business, then token)');

-- [TR] The email-change trigger refuses to run for another tenant's context, rather than burning nothing.
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.tenant_id', :'tb', false);
do $t$
declare msg text;
begin
  begin update business set contact_email = 'moved@s010.test' where id = current_setting('t010.biz_a')::uuid;
  exception when others then msg := sqlstate || ':' || sqlerrm; end;
  if msg is distinct from '42501:tenant_mismatch' then
    raise exception 'FAIL [TR] a contact_email change with another tenant in the context: expected 42501:tenant_mismatch, got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [TR] changing a contact_email under another tenant''s context is refused (the burn can never silently do nothing)';
end $t$;
select set_config('app.tenant_id', :'ta', false);

-- [CT] A claim link lives at most 72 h.
do $t$
declare msg text;
begin
  begin
    insert into claim_token (tenant_id, business_id, token_hash, created_at, expires_at)
    values (current_setting('t010.ta')::uuid, current_setting('t010.biz_e')::uuid, repeat('9', 64), now(), now() + interval '73 hours');
  exception when check_violation then msg := sqlerrm; end;
  if msg is null or msg not like '%expiry_max_72h%' then
    raise exception 'FAIL [CT] a claim token valid for 73 hours was accepted: %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [CT] a claim token cannot be valid for more than 72 hours';
end $t$;

-- [AP] Audit attribution. A 'staff' audit row must name the staff member the verified context names, whether it is
-- written by the application role (005's audit_append) or by a definer function (008's restrictive policy, replaced).
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false), set_config('app.account_id', '', false);
do $t$
declare r text; c record; msg text; ta uuid := current_setting('t010.ta')::uuid;
begin
  foreach r in array array['portico_definer', 'portico_app'] loop
    execute format('set role %I', r);
    -- the control: the actor the context names
    insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type)
    values (ta, 'staff', current_setting('t010.st1')::uuid, 'ap.control', 'ap');
    raise notice 'pass  [AP] % may write a staff audit row as the staff member in the context', r;
    for c in select * from (values
      ('another staff member',       'staff', current_setting('t010.stv')),
      ('no staff id at all',         'staff', ''),
      ('a business actor in a staff context', 'business', current_setting('t010.st1'))
    ) as v(label, actor, actor_id) loop
      msg := null;
      begin
        insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type)
        values (ta, c.actor, nullif(c.actor_id, '')::uuid, 'ap.forged', 'ap');
      exception when sqlstate '42501' then msg := sqlerrm; end;
      if msg is null or msg not like '%row-level security%' then
        raise exception 'FAIL [AP] % wrote a staff-attributed audit row naming %: %', r, c.label, coalesce(msg, '(accepted)');
      end if;
      raise notice 'pass  [AP] % cannot write an audit row naming %', r, c.label;
    end loop;
    reset role;
  end loop;
end $t$;
reset role;
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
do $t$
declare r text; msg text;
begin
  foreach r in array array['portico_definer', 'portico_app'] loop
    execute format('set role %I', r);
    msg := null;
    begin
      insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type)
      values (current_setting('t010.ta')::uuid, 'staff', current_setting('t010.st1')::uuid, 'ap.forged', 'ap');
    exception when sqlstate '42501' then msg := sqlerrm; end;
    reset role;
    if msg is null or msg not like '%row-level security%' then
      raise exception 'FAIL [AP] % wrote a staff audit row with NO staff actor in the context: %', r, coalesce(msg, '(accepted)');
    end if;
    raise notice 'pass  [AP] % cannot write a staff audit row when the context has no staff actor', r;
  end loop;
end $t$;
select pg_temp.s010_true(not exists (select 1 from audit_event where action = 'ap.forged') and (select count(*) = 2 from audit_event where action = 'ap.control'),
  '[AP] only the two control rows exist; no forged row landed');

-- [OR] An ORPHAN claim token: tenant A's token whose business belongs to tenant B. The recipient and the foreign
-- business's contact_email are BOTH the session account's address, so the address binding cannot refuse it:
-- only the tenant guard can (the same shape as definer_008's F11, here for 010's claim_business and token_consume).
insert into business (tenant_id, legal_name, contact_email, source)
values (:'tb'::uuid, 'Claim Co B2', 'orphan-owner@s010.test', 'migration');
insert into business_account (tenant_id, email, password_hash, status, email_verified_at)
values (:'ta'::uuid, 'orphan-owner@s010.test', '$argon2id$x', 'active', now());
select id::text as acc_or from business_account where tenant_id = :'ta'::uuid and email = 'orphan-owner@s010.test' \gset
select encode(digest('h-tokor-' || :'slug', 'sha256'), 'hex') as h_tok_or \gset
select set_config('t010.h_tok_or_v', :'h_tok_or', false);
insert into claim_token (tenant_id, business_id, token_hash, recipient_email, created_at, expires_at)
select :'ta'::uuid, b.id, :'h_tok_or', 'orphan-owner@s010.test', now(), now() + interval '1 day'
from business b where b.tenant_id = :'tb'::uuid and b.legal_name = 'Claim Co B2';
select set_config('app.actor_type', 'business', false), set_config('app.account_id', :'acc_or', false);
set role portico_auth;
do $t$
declare msg text;
begin
  begin perform * from claim_business(current_setting('t010.ta')::uuid, current_setting('t010.h_tok_or_v'));
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'claim_token_invalid' then
    raise exception 'FAIL [OR] claim_business with a token whose business is in another tenant: expected claim_token_invalid, got %', coalesce(msg, '(accepted)');
  end if;
  msg := null;
  begin perform * from token_consume(current_setting('t010.ta')::uuid, 'claim_invitation', current_setting('t010.h_tok_or_v'), false);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_invalid' then
    raise exception 'FAIL [OR] token_consume with a token whose business is in another tenant: expected token_invalid, got %', coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [OR] an orphan token (matching address, foreign tenant business) is refused by claim_business and token_consume: only the tenant guard can have refused it';
end $t$;
reset role;
select pg_temp.s010_true(
  (select consumed_at is null from claim_token where token_hash = :'h_tok_or')
  and (select account_id is null from business where tenant_id = :'tb'::uuid and legal_name = 'Claim Co B2'),
  '[OR] the orphan token is still unconsumed and the tenant B business is still unclaimed');
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);

-- [BA] business.account_id is the CLAIM: whoever can write it can take over a business with no token. It is written only by
-- claim_business (a definer function). The request path may still maintain the other columns (009's write split).
-- The request path may UPDATE exactly the nine columns W3's PATCH allow-list names (docs/reviews/W3-contract.md), and INSERT
-- none (no endpoint creates a business: public_submit, a definer function, does). contact_email is NOT among them: it is the
-- address a claim invitation is bound to, so a write there redirects the next invitation (and the trigger burns open tokens).
select pg_temp.s010_true(
  (select coalesce(string_agg(column_name, ',' order by column_name), '') from information_schema.columns
   where table_schema = 'public' and table_name = 'business' and has_column_privilege('portico_app', 'public.business', column_name, 'update'))
  = 'address_line1,address_line2,city,contact_name,contact_phone,dba,postal_code,state,website'
  and not exists (select 1 from information_schema.columns where table_schema = 'public' and table_name = 'business'
                  and has_column_privilege('portico_app', 'public.business', column_name, 'insert'))
  and not has_table_privilege('portico_app', 'business', 'delete')
  and not has_table_privilege('portico_app', 'business', 'truncate'),
  '[BA1] portico_app may UPDATE exactly the nine W3 allow-list columns of business and INSERT, DELETE or wipe none');
select coalesce(account_id::text, '') as ba_before from business where id = :'biz_e'::uuid \gset
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_app;
do $t$
declare msg text; st text;
begin
  begin update business set account_id = current_setting('t010.acc_ok')::uuid where id = current_setting('t010.biz_e')::uuid;
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for table business%' then
    raise exception 'FAIL [BA2] portico_app with a forged staff identity bound a business to an account of its choosing: % %', coalesce(st, '-'), coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [BA2] a forged staff context cannot bind a business to an account (42501)';
  msg := null; st := null;
  begin update business set contact_email = 'attacker@s010.test' where id = current_setting('t010.biz_e')::uuid;
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for table business%' then
    raise exception 'FAIL [BA2] portico_app with a forged staff identity redirected a business''s contact email (the next claim invitation): % %', coalesce(st, '-'), coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [BA2] nor redirect its contact email, the address the next claim invitation is bound to (42501)';
  update business set dba = 'Control Doing Business As' where id = current_setting('t010.biz_e')::uuid;
  raise notice 'pass  [BA3] and can still update the columns it is meant to maintain';
end $t$;
reset role;
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
select pg_temp.s010_true((select coalesce(account_id::text, '') = :'ba_before' from business where id = :'biz_e'::uuid),
  '[BA4] the business is still unclaimed');

-- [AE] record_auth_event writes the security-relevant actions (a sign-in, a lock, a verified address, a revoked session,
-- an invitation). The request-path role may record only the ONE action it owns, through its own narrow function; the full
-- function is portico_auth's. Otherwise an injection on the request path could write "claim.invited" or "auth.locked" rows
-- under the closed list's own authority.
select pg_temp.s010_true(
  not has_function_privilege('portico_app', 'record_auth_event(uuid,text,citext,inet,jsonb)', 'execute')
  and has_function_privilege('portico_auth', 'record_auth_event(uuid,text,citext,inet,jsonb)', 'execute')
  and has_function_privilege('portico_app', 'record_app_auth_event(uuid,text,citext,inet,jsonb)', 'execute')
  and not has_function_privilege('portico_auth', 'record_app_auth_event(uuid,text,citext,inet,jsonb)', 'execute'),
  '[AE1] portico_app cannot execute record_auth_event; it has record_app_auth_event, and portico_auth has the full function');
select count(*) as ae_before from audit_event where tenant_id = :'ta'::uuid and (action like 'auth.%' or action like 'claim.%') \gset
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.account_id', '', false);
set role portico_app;
do $t$
declare a text; msg text; st text; ta uuid := current_setting('t010.ta')::uuid; refused int := 0;
begin
  foreach a in array array['auth.login_succeeded', 'auth.login_failed', 'auth.locked', 'auth.unlocked', 'auth.password_reset_requested',
                           'auth.password_reset', 'auth.email_verification_sent', 'auth.email_verified', 'auth.mfa_enrolled',
                           'auth.mfa_failed', 'auth.session_revoked', 'auth.staff_invited', 'claim.invited', 'claim.failed',
                           'submission.accepted', 'not.an.action'] loop
    msg := null; st := null;
    begin perform record_app_auth_event(ta, a, null, null, null); exception when others then msg := sqlerrm; st := sqlstate; end;
    if st is distinct from '42501' or msg not like 'auth_action_not_allowed%' then
      raise exception 'FAIL [AE2] portico_app recorded % : % %', a, coalesce(st, '-'), coalesce(msg, '(accepted)');
    end if;
    refused := refused + 1;
  end loop;
  raise notice 'pass  [AE2] the request path is refused all % other actions (the closed list, and two that are not on it)', refused;

  perform record_app_auth_event(ta, 'auth.logout', null, '10.7.0.1', '{"actor":"staff"}'::jsonb);
  raise notice 'pass  [AE3] the request path may record auth.logout';

  msg := null; st := null;
  begin perform record_auth_event(ta, 'auth.logout', null, null, null); exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for function record_auth_event%' then
    raise exception 'FAIL [AE4] portico_app called the full record_auth_event: % %', coalesce(st, '-'), coalesce(msg, '(accepted)');
  end if;
  raise notice 'pass  [AE4] and cannot call the full record_auth_event at all (42501)';
end $t$;
reset role;
select pg_temp.s010_true(
  (select count(*) from audit_event where tenant_id = :'ta'::uuid and (action like 'auth.%' or action like 'claim.%')) = :'ae_before'::bigint + 1,
  '[AE5] exactly one audit row came out of all those calls: the auth.logout');

-- [RB] "In the same transaction": a rolled-back sign-in leaves no session and no audit row behind.
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
begin;
set role portico_auth;
select session_id::text as rb_sid from session_create(:'ta'::uuid, :'h_rb', null, null) \gset
reset role;
select count(*) as inside_n from app_session where token_hash = :'h_rb' \gset
rollback;
select pg_temp.s010_true(:'inside_n' = '1'
  and not exists (select 1 from app_session where token_hash = :'h_rb')
  and not exists (select 1 from audit_event where action = 'auth.login_succeeded' and after->>'session_id' = :'rb_sid'),
  '[RB] a sign-in that is rolled back leaves no session and no auth.login_succeeded row (they commit or vanish together)');
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);

-- Cleanup (privileged): tenants cascade to every fixture row.
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');
