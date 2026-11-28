-- Control coverage: behavioural proof of six row-level-security controls that no
-- earlier suite observed. The mutation gate found each of them neuterable
-- (policy changed to using (true), or the table's RLS switched off) with every
-- suite still green:
--   app_session.staff_only          auth_token.staff_only        login_attempt.staff_only
--   claim_token.staff_only          upload_intent.upload_intent_staff
--   submission_document.submission_document_access
--
-- Everything below runs as portico_app, with the session context set the way the
-- application sets it (app.tenant_id, app.actor_type, app.account_id). Nothing
-- reads pg_policies; each assertion observes rows seen, rows changed or an error.
--
-- The rules asserted (from 002 and 003):
--   * Five tables are STAFF-ONLY within the tenant. A business actor sees none of
--     their rows, not even rows that carry its own account id.
--   * submission_document follows its submission: staff see the tenant's documents;
--     a business sees the documents of submissions of ITS OWN business only.
--   * Nobody crosses a tenant, anonymous ('none') actors see nothing, and a write
--     that the policy refuses fails with SQLSTATE 42501 and the RLS message.
--
-- Positive controls: every "sees nothing" assertion has a sibling where the same
-- table, in the same session shape, sees the expected non-zero count, so a zero
-- cannot be an empty fixture.
--
-- Self-seeding under unique slugs ('cc-ctl-...'), pre-cleaned, and removed at the
-- end. Its helper functions carry the cc_ prefix and are dropped at the end.
\set ON_ERROR_STOP on

-- ---------------------------------------------------------------- helpers (superuser)
-- Pre-clean the helpers as well as the tenants: an interrupted earlier run, or an earlier version of
-- this file with a different signature, may have left cc_* functions behind (some of them able to see
-- past row-level security). Every function named cc_* in public goes, whatever its signature.
do $pre$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 'cc\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $pre$;
drop function if exists cc_expect_refused(text, text);

create or replace function cc_assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function cc_assert_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

-- 010 requires token hashes on app_session, auth_token and claim_token to be 64 lowercase hex
-- characters (the SHA-256 the application stores). Fixture hashes are derived from a readable seed.
create or replace function cc_hex(seed text) returns text language sql immutable as $fn$
  select md5(seed) || md5('x' || seed)
$fn$;

-- Set the session context exactly as the application does. Empty string = unset.
create or replace function cc_ctx(p_tenant text, p_actor text, p_account text)
returns void language plpgsql as $fn$
begin
  perform set_config('app.tenant_id',  coalesce(p_tenant, ''), false);
  perform set_config('app.actor_type', coalesce(p_actor, ''), false);
  perform set_config('app.account_id', coalesce(p_account, ''), false);
end $fn$;

-- How many rows of the fixture set cc.<tbl>.<which> the CURRENT session can see.
create or replace function cc_seen(p_tbl text, p_which text)
returns bigint language plpgsql as $fn$
declare n bigint;
begin
  execute format(
    'select count(*) from %I where id::text = any (string_to_array(current_setting(%L), '',''))',
    p_tbl, 'cc.' || p_tbl || '.' || p_which) into n;
  return n;
end $fn$;

-- Rows affected by a statement, run as the current (non-privileged) session.
create or replace function cc_rows(p_sql text)
returns bigint language plpgsql as $fn$
declare n bigint;
begin
  execute p_sql;
  get diagnostics n = row_count;
  return n;
end $fn$;

-- Rows affected by a write statement, or -1 when the role lacks the privilege for it (SQLSTATE
-- 42501, "permission denied"). Used for DELETEs, and for the marker UPDATE on submission_document,
-- where 009 revoked every UPDATE: the marker can never land there, which is the point.
create or replace function cc_delete_outcome(p_sql text)
returns bigint language plpgsql as $fn$
declare n bigint;
begin
  execute p_sql;
  get diagnostics n = row_count;
  return n;
exception when sqlstate '42501' then
  return -1;
end $fn$;

-- The write must be REFUSED: SQLSTATE 42501 and the row-level-security message.
create or replace function cc_expect_refused(p_sql text, label text, p_msg_like text default '%row-level security%')
returns void language plpgsql as $fn$
declare refused boolean := false; msg text;
begin
  begin
    execute p_sql;
  exception when sqlstate '42501' then
    refused := true; msg := sqlerrm;
  end;
  if not refused then raise exception 'FAIL % : the write was accepted', label; end if;
  if msg not like p_msg_like then
    raise exception 'FAIL % : refused, but with the wrong message (wanted like %): %', label, p_msg_like, msg;
  end if;
  raise notice 'pass  %', label;
end $fn$;

-- A well-formed INSERT for each table. tenant and submission come from fixture settings,
-- so the same text is used for "own tenant" and "other tenant" and only the settings differ.
create or replace function cc_ins(p_tbl text, p_tenant_key text, p_sub_key text default 'cc.s1')
returns text language plpgsql as $fn$
begin
  return case p_tbl
    when 'app_session' then format(
      'insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values (current_setting(%L)::uuid, ''staff'', current_setting(''cc.sa'')::uuid, cc_hex(''cc-ins-'' || gen_random_uuid()), now() + interval ''1 hour'')', p_tenant_key)
    when 'auth_token' then format(
      'insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values (current_setting(%L)::uuid, ''password_reset'', ''cc-ins@cc.test'', cc_hex(''cc-ins-'' || gen_random_uuid()), now() + interval ''1 hour'')', p_tenant_key)
    when 'login_attempt' then format(
      'insert into login_attempt (tenant_id, actor_type, email, succeeded) values (current_setting(%L)::uuid, ''staff'', ''cc-ins@cc.test'', false)', p_tenant_key)
    when 'claim_token' then format(
      'insert into claim_token (tenant_id, business_id, token_hash, recipient_email, consumed_at, expires_at) values (current_setting(%L)::uuid, current_setting(''cc.b1'')::uuid, cc_hex(''cc-ins-'' || gen_random_uuid()), ''cc-ins@cc.test'', now(), now() + interval ''1 hour'')', p_tenant_key)
    when 'submission_document' then format(
      'insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum) values (current_setting(%L)::uuid, current_setting(%L)::uuid, ''f.pdf'', ''application/pdf'', 10, ''cc-ins-'' || gen_random_uuid(), ''x'')', p_tenant_key, p_sub_key)
    when 'upload_intent' then format(
      'insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at) values (current_setting(%L)::uuid, ''cc-ins-'' || gen_random_uuid(), ''application/pdf'', 100, now() + interval ''1 hour'')', p_tenant_key)
  end;
end $fn$;

-- A harmless no-op UPDATE of the fixture set, to count rows the session may update.
create or replace function cc_upd(p_tbl text, p_which text)
returns text language plpgsql as $fn$
begin
  return format('update %I set %s where id::text = any (string_to_array(current_setting(%L), '',''))',
    p_tbl,
    case p_tbl when 'app_session' then 'last_seen_at = last_seen_at'
               when 'login_attempt' then 'succeeded = succeeded'
               when 'upload_intent' then 'max_bytes = max_bytes'
               when 'submission_document' then 'scan_status = scan_status'
               else 'expires_at = expires_at' end,
    'cc.' || p_tbl || '.' || p_which);
end $fn$;

create or replace function cc_move(p_tbl text, p_which text)   -- try to re-home rows to tenant B
returns text language sql as $fn$
  select format('update %I set tenant_id = current_setting(''cc.tb'')::uuid where id::text = any (string_to_array(current_setting(%L), '',''))',
                p_tbl, 'cc.' || p_tbl || '.' || p_which)
$fn$;

create or replace function cc_del(p_tbl text, p_which text)
returns text language sql as $fn$
  select format('delete from %I where id::text = any (string_to_array(current_setting(%L), '',''))',
                p_tbl, 'cc.' || p_tbl || '.' || p_which)
$fn$;

-- An unconditioned UPDATE that leaves a marker only a real write can leave. The marker column is
-- one portico_app may update on every table (submission_document: scan_status only, per 009).
create or replace function cc_mark(p_tbl text)
returns text language sql as $fn$
  select 'update ' || quote_ident(p_tbl) || ' set ' || case p_tbl
    when 'app_session'         then 'user_agent = ''cc-marker'''
    when 'auth_token'          then 'email = ''cc-marker@cc.test'''
    when 'login_attempt'       then 'email = ''cc-marker@cc.test'''
    when 'claim_token'         then 'token_hash = cc_hex(''cc-marker-'' || id::text)'
    when 'submission_document' then 'scan_status = ''skipped'''
    when 'upload_intent'       then 'declared_type = ''cc/marker'''
  end
$fn$;

-- The privileged observer for the two helpers below. SECURITY DEFINER, owned by whoever loads
-- this file (the superuser), so row-level security does not hide rows from it. Read-only.
create or replace function cc_marked(p_tbl text, p_which text)
returns bigint language plpgsql security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare n bigint;
begin
  execute format('select count(*) from %I where id::text = any (string_to_array(current_setting(%L), '',''))',
                 p_tbl, 'cc.' || p_tbl || '.' || p_which)
    || ' and ' || case p_tbl
         when 'app_session'         then 'user_agent = ''cc-marker'''
         when 'auth_token'          then 'email = ''cc-marker@cc.test'''
         when 'login_attempt'       then 'email = ''cc-marker@cc.test'''
         when 'claim_token'         then 'token_hash = cc_hex(''cc-marker-'' || id::text)'
         when 'submission_document' then 'scan_status = ''skipped'''
         when 'upload_intent'       then 'declared_type = ''cc/marker'''
       end
    into n;
  return n;
end $fn$;

create or replace function cc_alive(p_tbl text, p_which text)
returns bigint language plpgsql security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare n bigint;
begin
  execute format('select count(*) from %I where id::text = any (string_to_array(current_setting(%L), '',''))',
                 p_tbl, 'cc.' || p_tbl || '.' || p_which) into n;
  return n;
end $fn$;

-- These two see past row-level security, so they are not left executable by PUBLIC. The suite itself
-- calls them as portico_app (inside its DO blocks), so portico_app alone is granted EXECUTE, for the
-- length of this run: both functions are dropped at the end of the file.
revoke all on function cc_marked(text, text) from public;
revoke all on function cc_alive(text, text) from public;
grant execute on function cc_marked(text, text) to portico_app;
grant execute on function cc_alive(text, text) to portico_app;

-- ---------------------------------------------------------------- fixture (superuser)
-- Pre-clean: anything an interrupted earlier run of this suite left behind.
delete from tenant where slug like 'cc-ctl-%';

select 'cc-ctl-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'CC A'), (:'slug' || '-b', 'CC B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset

insert into staff_user (tenant_id, email, password_hash, display_name, role) values
  (:'ta'::uuid, 'sa@cc.test', 'HASH', 'SA', 'staff_admin'),
  (:'tb'::uuid, 'sb@cc.test', 'HASH', 'SB', 'staff_admin');
insert into business_account (tenant_id, email, status) values
  (:'ta'::uuid, 'acct1@cc.test', 'active'),
  (:'ta'::uuid, 'acct2@cc.test', 'active'),
  (:'tb'::uuid, 'acctb@cc.test', 'active');
insert into business (tenant_id, account_id, legal_name)
select a.tenant_id, a.id, 'CC biz ' || a.email from business_account a where a.email like '%@cc.test';
insert into form_definition (tenant_id, key, version, title, schema) values
  (:'ta'::uuid, 'cc', 1, 'CC', '{}'), (:'tb'::uuid, 'cc', 1, 'CC', '{}');
insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
select b.tenant_id, b.id, f.id, 1, '{}'
from business b join form_definition f on f.tenant_id = b.tenant_id and f.key = 'cc'
where b.legal_name like 'CC biz %';

select (select id::text from staff_user where email = 'sa@cc.test')                    as sa,
       (select id::text from staff_user where email = 'sb@cc.test')                    as sb,
       (select id::text from business_account where email = 'acct1@cc.test')           as acct1,
       (select id::text from business_account where email = 'acct2@cc.test')           as acct2,
       (select id::text from business_account where email = 'acctb@cc.test')           as acctb,
       (select id::text from business where legal_name = 'CC biz acct1@cc.test')       as b1,
       (select id::text from business where legal_name = 'CC biz acct2@cc.test')       as b2,
       (select id::text from business where legal_name = 'CC biz acctb@cc.test')       as bb,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'CC biz acct1@cc.test')                                  as s1,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'CC biz acct2@cc.test')                                  as s2,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'CC biz acctb@cc.test')                                  as sbb \gset

-- Two rows in tenant A and one in tenant B per table. The tenant-A rows carry both a
-- staff-side and a business-side identity, so a business-actor "sees none" is not vacuous.
insert into app_session (tenant_id, actor_type, staff_id, account_id, token_hash, expires_at) values
  (:'ta'::uuid, 'staff',    :'sa'::uuid, null,          cc_hex(:'slug' || '-as-a1'), now() + interval '1 day'),
  (:'ta'::uuid, 'business', null,        :'acct1'::uuid, cc_hex(:'slug' || '-as-a2'), now() + interval '1 day'),
  (:'tb'::uuid, 'staff',    :'sb'::uuid, null,          cc_hex(:'slug' || '-as-b1'), now() + interval '1 day');
insert into auth_token (tenant_id, purpose, staff_id, account_id, email, token_hash, expires_at) values
  (:'ta'::uuid, 'password_reset',     :'sa'::uuid, null,           'sa@cc.test',    cc_hex(:'slug' || '-at-a1'), now() + interval '30 minutes'),   -- a reset link lives at most an hour (014)
  (:'ta'::uuid, 'email_verification', null,        :'acct1'::uuid, 'acct1@cc.test', cc_hex(:'slug' || '-at-a2'), now() + interval '1 day'),
  (:'tb'::uuid, 'password_reset',     :'sb'::uuid, null,           'sb@cc.test',    cc_hex(:'slug' || '-at-b1'), now() + interval '30 minutes');
insert into login_attempt (tenant_id, actor_type, email, succeeded) values
  (:'ta'::uuid, 'staff',    'cc-la-a1@cc.test', false),
  (:'ta'::uuid, 'business', 'cc-la-a2@cc.test', false),
  (:'tb'::uuid, 'staff',    'cc-la-b1@cc.test', false);
insert into claim_token (tenant_id, business_id, token_hash, expires_at) values
  (:'ta'::uuid, :'b1'::uuid, cc_hex(:'slug' || '-ct-a1'), now() + interval '1 day'),
  (:'ta'::uuid, :'b2'::uuid, cc_hex(:'slug' || '-ct-a2'), now() + interval '1 day'),
  (:'tb'::uuid, :'bb'::uuid, cc_hex(:'slug' || '-ct-b1'), now() + interval '1 day');
insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum) values
  (:'ta'::uuid, :'s1'::uuid,  'own.pdf',   'application/pdf', 10, :'slug' || '-sd-a1', 'x'),
  (:'ta'::uuid, :'s2'::uuid,  'other.pdf', 'application/pdf', 10, :'slug' || '-sd-a2', 'x'),
  (:'tb'::uuid, :'sbb'::uuid, 'b.pdf',     'application/pdf', 10, :'slug' || '-sd-b1', 'x');
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, account_id, expires_at) values
  (:'ta'::uuid, :'slug' || '-ui-a1', 'application/pdf', 100, :'acct1'::uuid, now() + interval '1 day'),
  (:'ta'::uuid, :'slug' || '-ui-a2', 'application/pdf', 100, null,           now() + interval '1 day'),
  (:'tb'::uuid, :'slug' || '-ui-b1', 'application/pdf', 100, :'acctb'::uuid, now() + interval '1 day');

-- Fixture id sets and identities, handed to the helpers as settings (psql variables are
-- not interpolated inside function bodies). a = tenant A rows, b = tenant B rows,
-- a_hidden = tenant A rows that a business actor of account 1 must not reach.
select set_config('cc.ta', :'ta', false), set_config('cc.tb', :'tb', false),
       set_config('cc.sa', :'sa', false), set_config('cc.b1', :'b1', false),
       set_config('cc.s1', :'s1', false), set_config('cc.s2', :'s2', false),
       set_config('cc.acct1', :'acct1', false), set_config('cc.acct2', :'acct2', false);

select set_config('cc.app_session.a',        (select string_agg(id::text, ',') from app_session where token_hash in (cc_hex(:'slug' || '-as-a1'), cc_hex(:'slug' || '-as-a2'))), false),
       set_config('cc.app_session.a_hidden', (select string_agg(id::text, ',') from app_session where token_hash in (cc_hex(:'slug' || '-as-a1'), cc_hex(:'slug' || '-as-a2'))), false),
       set_config('cc.app_session.b',        (select string_agg(id::text, ',') from app_session where token_hash = cc_hex(:'slug' || '-as-b1')), false),
       set_config('cc.auth_token.a',         (select string_agg(id::text, ',') from auth_token where token_hash in (cc_hex(:'slug' || '-at-a1'), cc_hex(:'slug' || '-at-a2'))), false),
       set_config('cc.auth_token.a_hidden',  (select string_agg(id::text, ',') from auth_token where token_hash in (cc_hex(:'slug' || '-at-a1'), cc_hex(:'slug' || '-at-a2'))), false),
       set_config('cc.auth_token.b',         (select string_agg(id::text, ',') from auth_token where token_hash = cc_hex(:'slug' || '-at-b1')), false),
       set_config('cc.login_attempt.a',        (select string_agg(id::text, ',') from login_attempt where email in ('cc-la-a1@cc.test','cc-la-a2@cc.test')), false),
       set_config('cc.login_attempt.a_hidden', (select string_agg(id::text, ',') from login_attempt where email in ('cc-la-a1@cc.test','cc-la-a2@cc.test')), false),
       set_config('cc.login_attempt.b',        (select string_agg(id::text, ',') from login_attempt where email = 'cc-la-b1@cc.test'), false),
       set_config('cc.claim_token.a',        (select string_agg(id::text, ',') from claim_token where token_hash in (cc_hex(:'slug' || '-ct-a1'), cc_hex(:'slug' || '-ct-a2'))), false),
       set_config('cc.claim_token.a_hidden', (select string_agg(id::text, ',') from claim_token where token_hash in (cc_hex(:'slug' || '-ct-a1'), cc_hex(:'slug' || '-ct-a2'))), false),
       set_config('cc.claim_token.b',        (select string_agg(id::text, ',') from claim_token where token_hash = cc_hex(:'slug' || '-ct-b1')), false),
       set_config('cc.submission_document.a',        (select string_agg(id::text, ',') from submission_document where storage_key like :'slug' || '-sd-a%'), false),
       set_config('cc.submission_document.a_hidden', (select string_agg(id::text, ',') from submission_document where storage_key = :'slug' || '-sd-a2'), false),
       set_config('cc.submission_document.b',        (select string_agg(id::text, ',') from submission_document where storage_key like :'slug' || '-sd-b%'), false),
       set_config('cc.upload_intent.a',        (select string_agg(id::text, ',') from upload_intent where storage_key like :'slug' || '-ui-a%'), false),
       set_config('cc.upload_intent.a_hidden', (select string_agg(id::text, ',') from upload_intent where storage_key like :'slug' || '-ui-a%'), false),
       set_config('cc.upload_intent.b',        (select string_agg(id::text, ',') from upload_intent where storage_key like :'slug' || '-ui-b%'), false);

-- Fixture sanity, as the superuser: the sets hold what the assertions below assume.
-- Without this, "sees 0" could be an empty set.
do $t$
declare tbl text; n bigint;
begin
  foreach tbl in array array['app_session','auth_token','login_attempt','claim_token','submission_document','upload_intent'] loop
    execute format('select count(*) from %I where id::text = any (string_to_array(current_setting(%L), '',''))', tbl, 'cc.' || tbl || '.a') into n;
    if n <> 2 then raise exception 'FIXTURE % : tenant A set holds % rows, expected 2', tbl, n; end if;
    execute format('select count(*) from %I where id::text = any (string_to_array(current_setting(%L), '',''))', tbl, 'cc.' || tbl || '.b') into n;
    if n <> 1 then raise exception 'FIXTURE % : tenant B set holds % rows, expected 1', tbl, n; end if;
  end loop;
end $t$;

-- ---------------------------------------------------------------- the matrix (portico_app)
set role portico_app;

-- READS. One block per table; the [R n] tag names the assertion in a failure message.
do $t$
declare
  tbl text;
  biz_expect bigint;
begin
  foreach tbl in array array['app_session','auth_token','login_attempt','claim_token','submission_document','upload_intent'] loop
    -- Staff-only tables: a business actor sees no row, not even one carrying its own account id.
    -- submission_document: a business sees the documents of its own submission, and no others.
    biz_expect := case when tbl = 'submission_document' then 1 else 0 end;

    perform cc_ctx(current_setting('cc.ta'), 'staff', '');
    perform cc_assert_eq(cc_seen(tbl, 'a'), 2, format('[R1 %s] staff of tenant A sees both tenant A rows', tbl));
    perform cc_assert_eq(cc_seen(tbl, 'b'), 0, format('[R2 %s] staff of tenant A sees none of tenant B''s rows', tbl));

    perform cc_ctx(current_setting('cc.tb'), 'staff', '');
    perform cc_assert_eq(cc_seen(tbl, 'a'), 0, format('[R3 %s] staff of tenant B sees none of tenant A''s rows', tbl));
    perform cc_assert_eq(cc_seen(tbl, 'b'), 1, format('[R4 %s] staff of tenant B sees its own row', tbl));

    perform cc_ctx(current_setting('cc.ta'), 'business', current_setting('cc.acct1'));
    perform cc_assert_eq(cc_seen(tbl, 'a'), biz_expect,
      format('[R5 %s] business (account 1) sees exactly %s of tenant A''s rows', tbl, biz_expect));
    perform cc_assert_eq(cc_seen(tbl, 'a_hidden'), 0,
      format('[R6 %s] business (account 1) sees none of the rows that are not its own', tbl));
    perform cc_assert_eq(cc_seen(tbl, 'b'), 0, format('[R7 %s] business (account 1) sees none of tenant B''s rows', tbl));

    perform cc_ctx(current_setting('cc.tb'), 'business', current_setting('cc.acct1'));
    perform cc_assert_eq(cc_seen(tbl, 'a'), 0,
      format('[R8 %s] a business actor in tenant B, given tenant A''s account id, sees nothing of tenant A', tbl));

    perform cc_ctx(current_setting('cc.ta'), 'business', '');
    perform cc_assert_eq(cc_seen(tbl, 'a'), 0, format('[R9 %s] a business actor with no account sees nothing', tbl));

    perform cc_ctx(current_setting('cc.ta'), 'none', '');
    perform cc_assert_eq(cc_seen(tbl, 'a'), 0, format('[R10 %s] an anonymous (none) actor sees nothing', tbl));

    perform cc_ctx('', 'staff', '');
    perform cc_assert_eq(cc_seen(tbl, 'a'), 0, format('[R11 %s] staff with no tenant in the session sees nothing', tbl));

    perform cc_ctx(current_setting('cc.ta'), 'business', current_setting('cc.acct2'));
    perform cc_assert_eq(cc_seen(tbl, 'a'), biz_expect,
      format('[R12 %s] business (account 2) sees exactly %s of tenant A''s rows', tbl, biz_expect));
    if tbl = 'submission_document' then
      -- Positive control for the ownership rule: the document account 1 cannot see is account 2's own.
      perform cc_assert_eq(cc_seen(tbl, 'a_hidden'), 1, '[R13 submission_document] business (account 2) sees its own document');
    end if;
  end loop;
end $t$;

-- WRITES. Refused inserts must fail 42501 with the RLS message; refused updates and deletes
-- must touch zero rows. Each table has a staff-of-tenant-A write that succeeds as the control.
do $t$
declare
  tbl text;
  del_exp bigint;
  wd boolean;            -- write-denied: portico_app holds no INSERT/UPDATE on this table at all
  insert_msg text;
begin
  foreach tbl in array array['app_session','auth_token','login_attempt','claim_token','submission_document','upload_intent'] loop
    -- 010 revoked INSERT and UPDATE on app_session, auth_token and login_attempt from portico_app: every
    -- write to them goes through a definer function. For these three the write refusals below are
    -- "permission denied" (raised before any policy is consulted); the READ assertions above are unchanged
    -- and are what keep the staff_only policy and the RLS switch on these tables observable.
    wd := tbl in ('app_session','auth_token','login_attempt','claim_token');
    insert_msg := case when wd then 'permission denied%' else '%row-level security%' end;

    -- INSERT
    perform cc_ctx(current_setting('cc.ta'), 'staff', '');
    if wd then
      perform cc_expect_refused(cc_ins(tbl, 'cc.ta'), format('[W1 %s] staff of tenant A cannot insert a row at all (no INSERT grant: written only by definer functions)', tbl), insert_msg);
    else
      perform cc_assert_eq(cc_rows(cc_ins(tbl, 'cc.ta')), 1, format('[W1 %s] staff of tenant A can insert a row in its tenant', tbl));
    end if;
    perform cc_expect_refused(cc_ins(tbl, 'cc.tb'), format('[W2 %s] staff of tenant A cannot insert a row for tenant B', tbl), insert_msg);

    perform cc_ctx(current_setting('cc.tb'), 'staff', '');
    perform cc_expect_refused(cc_ins(tbl, 'cc.ta'), format('[W3 %s] staff of tenant B cannot insert a row for tenant A', tbl), insert_msg);

    perform cc_ctx(current_setting('cc.ta'), 'business', current_setting('cc.acct1'));
    -- For documents the target is the OTHER account's submission, which a business must not write to.
    perform cc_expect_refused(cc_ins(tbl, 'cc.ta', 'cc.s2'), format('[W4 %s] a business actor cannot insert a row it does not own', tbl), insert_msg);

    perform cc_ctx(current_setting('cc.ta'), 'none', '');
    perform cc_expect_refused(cc_ins(tbl, 'cc.ta'), format('[W5 %s] an anonymous actor cannot insert', tbl), insert_msg);

    -- UPDATE
    perform cc_ctx(current_setting('cc.ta'), 'staff', '');
    if tbl = 'submission_document' or wd then
      -- 009 revoked every UPDATE on submission_document (no scanner yet; deny by default) and 010 did the
      -- same for app_session, auth_token and login_attempt, so there is no positive update control here,
      -- and the refusal is the control instead.
      perform cc_expect_refused(cc_upd(tbl, 'a'), format('[W6 %s] staff of tenant A cannot update a row (no UPDATE grant)', tbl),
                                'permission denied%');
    else
      perform cc_assert_eq(cc_rows(cc_upd(tbl, 'a')), 2, format('[W6 %s] staff of tenant A can update both tenant A rows', tbl));
    end if;
    -- submission_document and the three session/token tables: no UPDATE grant on tenant_id, so the refusal is
    -- "permission denied" there, before row-level security is reached; elsewhere it is the policy.
    perform cc_expect_refused(cc_move(tbl, 'a'), format('[W7 %s] staff of tenant A cannot re-home a row to tenant B', tbl),
      case when tbl = 'submission_document' or wd then 'permission denied%' else '%row-level security%' end);

    -- W8-W10 run an UNCONDITIONED marker UPDATE and then ask, as the privileged observer, whether
    -- any tenant A row carries the marker. A statement with a WHERE clause is also gated by the
    -- table's SELECT policy, so a neutered UPDATE policy alone would hide behind it; with no WHERE
    -- clause only the write policies stand in the way, and the marker shows what really changed.
    perform cc_ctx(current_setting('cc.tb'), 'staff', '');
    perform cc_delete_outcome(cc_mark(tbl));
    perform cc_assert_eq(cc_marked(tbl, 'a'), 0, format('[W8 %s] staff of tenant B updates none of tenant A''s rows', tbl));
    -- Positive control: the same statement DID land on tenant B's own row, so a zero above is the
    -- policies at work and not a marker that can never stick. (submission_document: no UPDATE grant
    -- at all since 009, so the marker cannot land there and its control is 0.)
    perform cc_assert_eq(cc_marked(tbl, 'b'), case when tbl = 'submission_document' or wd then 0 else 1 end,
      format('[W8b %s] %s', tbl, case when tbl = 'submission_document' or wd
        then 'the marker cannot land on tenant B staff''s own row either (no UPDATE grant)'
        else 'the marker update does land on tenant B staff''s own row' end));

    perform cc_ctx(current_setting('cc.ta'), 'business', current_setting('cc.acct1'));
    perform cc_delete_outcome(cc_mark(tbl));
    perform cc_assert_eq(cc_marked(tbl, 'a'), 0, format('[W9 %s] a business actor updates none of tenant A''s rows, its own included', tbl));

    perform cc_ctx(current_setting('cc.ta'), 'none', '');
    perform cc_delete_outcome(cc_mark(tbl));
    perform cc_assert_eq(cc_marked(tbl, 'a'), 0, format('[W10 %s] an anonymous actor updates nothing', tbl));

    -- DELETE, with an EXACT expectation per table. -1 = portico_app holds no DELETE grant on the
    -- table (42501 "permission denied", raised before any policy is consulted). 0 = it does, and
    -- row-level security leaves no row visible to delete. The only table here with a DELETE grant
    -- is claim_token; 009 revoked it on submission_document.
    del_exp := -1;   -- 010 also revoked DELETE on claim_token: no table here carries a DELETE grant any more
    perform cc_ctx(current_setting('cc.tb'), 'staff', '');
    perform cc_assert_eq(cc_delete_outcome(cc_del(tbl, 'a')), del_exp, format('[W11 %s] staff of tenant B deletes none of tenant A''s rows (%s)', tbl, del_exp));

    perform cc_ctx(current_setting('cc.ta'), 'business', current_setting('cc.acct1'));
    perform cc_assert_eq(cc_delete_outcome(cc_del(tbl, 'a_hidden')), del_exp, format('[W12 %s] a business actor deletes none of the rows that are not its own (%s)', tbl, del_exp));

    perform cc_ctx(current_setting('cc.ta'), 'none', '');
    perform cc_assert_eq(cc_delete_outcome(cc_del(tbl, 'a')), del_exp, format('[W13 %s] an anonymous actor deletes nothing (%s)', tbl, del_exp));

    -- W15: the same reasoning for DELETE. Unconditioned statements, then the observer counts what
    -- is left of tenant A's two rows. (Staff of tenant B may legitimately remove its OWN claim_token
    -- row here, which is why [I2] expects 0 for claim_token.)
    perform cc_ctx(current_setting('cc.tb'), 'staff', '');
    perform cc_delete_outcome(format('delete from %I', tbl));
    perform cc_ctx(current_setting('cc.ta'), 'business', current_setting('cc.acct1'));
    perform cc_delete_outcome(format('delete from %I', tbl));
    perform cc_ctx(current_setting('cc.ta'), 'none', '');
    perform cc_delete_outcome(format('delete from %I', tbl));
    perform cc_assert_eq(cc_alive(tbl, 'a'), 2,
      format('[W15 %s] unconditioned deletes by tenant B staff, a business and an anonymous actor leave tenant A''s rows alone', tbl));

    -- Control. Where portico_app holds DELETE (claim_token), staff of tenant A can delete the row it
    -- inserted in W1. Where it does not, staff cannot either: the revoke binds the strongest actor
    -- (submission_document: documents are evidence and are never removed through an app session).
    perform cc_ctx(current_setting('cc.ta'), 'staff', '');
    perform cc_assert_eq(cc_delete_outcome(cc_del(tbl, 'a')), -1,
      format('[W14 %s] staff of tenant A holds no DELETE grant either', tbl));
  end loop;
end $t$;

-- Nothing the refused writes aimed at moved or vanished (superuser view).
reset role;
do $t$
declare
  tbl text; n bigint;
begin
  foreach tbl in array array['app_session','auth_token','login_attempt','claim_token','submission_document','upload_intent'] loop
    execute format('select count(*) from %I where tenant_id = current_setting(''cc.ta'')::uuid and id::text = any (string_to_array(current_setting(%L), '',''))',
                   tbl, 'cc.' || tbl || '.a') into n;
    perform cc_assert_eq(n, 2, format('[I1 %s] both tenant A rows are still there, still in tenant A', tbl));
    execute format('select count(*) from %I where tenant_id = current_setting(''cc.tb'')::uuid and id::text = any (string_to_array(current_setting(%L), '',''))',
                   tbl, 'cc.' || tbl || '.b') into n;
    perform cc_assert_eq(n, 1, format('[I2 %s] the tenant B row is still there, still in tenant B', tbl));
  end loop;
end $t$;

-- [SU] staff_user is write-denied to portico_app like the session and token tables: every write is "permission denied"
-- (raised before any policy is consulted), for the strongest actor there is, staff of the row's own tenant.
set role portico_app;
select cc_ctx(current_setting('cc.ta'), 'staff', '');
select cc_expect_refused('update staff_user set role = ''staff_admin'' where tenant_id = current_setting(''cc.ta'')::uuid',
  '[SU1] staff of tenant A cannot update a staff_user row (no UPDATE grant)', 'permission denied%');
select cc_expect_refused('insert into staff_user (tenant_id, email, password_hash, display_name, role) values (current_setting(''cc.ta'')::uuid, ''cc-su@cc.test'', ''H'', ''x'', ''staff_admin'')',
  '[SU2] staff of tenant A cannot insert a staff_user row (no INSERT grant)', 'permission denied%');
select cc_expect_refused('delete from staff_user where tenant_id = current_setting(''cc.ta'')::uuid',
  '[SU3] staff of tenant A cannot remove a staff_user row (no DELETE grant)', 'permission denied%');
reset role;

-- [PL] The write-denied tables are protected by TWO things, and the behavioural assertions above only see the
-- first through reads: portico_app has no write grant (privileges), and the staff_only policy still gates every
-- read. They also depend on the definer policies that let the functions write. List them, so a dropped or
-- renamed policy is a visible failure and not only a mutant that happens to be killed.
select cc_assert_true(
  (select count(*) = 4 from pg_policies where schemaname = 'public' and policyname = 'staff_only'
     and tablename in ('app_session', 'auth_token', 'login_attempt', 'claim_token') and permissive = 'PERMISSIVE'),
  '[PL1] staff_only is still a policy on app_session, auth_token, login_attempt and claim_token');
select cc_assert_true(
  (select array_agg(tablename || '.' || policyname order by tablename, policyname) from pg_policies
   where schemaname = 'public' and policyname like 'definer\_%'
     and tablename in ('app_session', 'auth_token', 'claim_token', 'business_account'))
  = array['app_session.definer_insert', 'app_session.definer_select', 'app_session.definer_update',
          'auth_token.definer_insert', 'auth_token.definer_select', 'auth_token.definer_update',
          'business_account.definer_insert', 'business_account.definer_select', 'business_account.definer_update',
          'claim_token.definer_insert', 'claim_token.definer_select', 'claim_token.definer_update'],
  '[PL2] the twelve definer policies (008 and 010) on the session, token and account tables are all present, and no others');
select cc_assert_true(
  (select count(*) = 2 from pg_policies where schemaname = 'public' and tablename = 'audit_event'
     and policyname in ('audit_append', 'definer_insert_actor_type')),
  '[PL3] the audit attribution policies (audit_append, definer_insert_actor_type) are both present');

-- Cleanup (superuser): tenants cascade to every fixture row.
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');
drop function cc_del(text, text);
drop function cc_move(text, text);
drop function cc_upd(text, text);
drop function cc_ins(text, text, text);
drop function cc_expect_refused(text, text, text);
drop function cc_mark(text);
drop function cc_marked(text, text);
drop function cc_alive(text, text);
drop function cc_delete_outcome(text);
drop function cc_rows(text);
drop function cc_seen(text, text);
drop function cc_ctx(text, text, text);
drop function cc_assert_true(boolean, text);
drop function cc_assert_eq(bigint, bigint, text);
drop function cc_hex(text);
