-- Proves 008: every security-definer function is owned by the NOLOGIN, non-superuser,
-- non-bypassrls role portico_definer, is pinned to a safe search_path, and STILL WORKS.
--
-- Before 008 the definer functions worked only because the migration role that owned
-- them is a superuser and so bypasses FORCE ROW LEVEL SECURITY. Changing the owner
-- subjects them to RLS. A function that then silently returns zero rows, or updates
-- zero rows, does not raise: login simply fails closed while every structural check
-- stays green. So the second half of this file calls each re-owned function as
-- portico_app against real fixture rows and asserts the EFFECT (rows returned, rows
-- written, audit rows present), not merely that the call did not error.
--
-- Self-seeding: its own tenants under a unique slug, ids captured as the privileged
-- role before `set role portico_app`. The helpers live in pg_temp, so they vanish
-- with the session and this file neither drops nor leaves anything behind except
-- through the final tenant delete (which cascades). They are only ever called as
-- the privileged role, never under `set role`.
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

-- ===========================================================================
-- Structure (privileged role)
-- ===========================================================================

-- [S1] Every security-definer function in the public schema is owned by portico_definer.
select pg_temp.s008_assert_true(
  (select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'public' and p.prosecdef) >= 13
  and not exists (select 1 from pg_proc p join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'public' and p.prosecdef and pg_get_userbyid(p.proowner) <> 'portico_definer'),
  '[S1] every security definer function is owned by portico_definer; not yet: '
  || coalesce((select string_agg(p.proname || ' (' || pg_get_userbyid(p.proowner) || ')', ', ' order by p.proname)
               from pg_proc p join pg_namespace n on n.oid = p.pronamespace
               where n.nspname = 'public' and p.prosecdef and pg_get_userbyid(p.proowner) <> 'portico_definer'), 'none'));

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

-- [S5] The definer role holds no destructive table privilege anywhere.
select pg_temp.s008_assert_true(
  exists (select 1 from information_schema.role_table_grants where grantee = 'portico_definer')
  and not exists (select 1 from information_schema.role_table_grants
                  where grantee = 'portico_definer'
                    and privilege_type in ('DELETE','TRUNCATE','REFERENCES','TRIGGER')),
  '[S5] portico_definer has table privileges, and none of DELETE, TRUNCATE, REFERENCES, TRIGGER');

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

-- ===========================================================================
-- Fixture (privileged role). Two tenants. Fixed names are safe: each is scoped to a
-- tenant created here, and tokens and keys carry the unique slug.
-- ===========================================================================
select 's008-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'S008 A'), (:'slug' || '-b', 'S008 B');

insert into staff_user (tenant_id, email, password_hash, display_name, role)
select t.id, u.email, 'HASH-' || u.email, 'S', 'staff_admin'
from tenant t
join (values ('login@s008.test'), ('lock@s008.test'), ('nine@s008.test')) as u(email)
  on t.slug = :'slug' || '-a';
insert into staff_user (tenant_id, email, password_hash, display_name, role)
select id, 'victim@s008.test', 'HASH', 'S', 'staff_admin' from tenant where slug = :'slug' || '-b';

insert into business_account (tenant_id, email, password_hash, status)
select id, 'acct@s008.test', 'ACCTHASH', 'active' from tenant where slug = :'slug' || '-a';

insert into form_definition (tenant_id, key, version, title, schema, is_active)
select id, 'reg008', 1, 'S008 Registration', '{"fields":[]}'::jsonb, true
from tenant where slug = :'slug' || '-a';

insert into business (tenant_id, legal_name, source)
select id, 'Claimable 008', 'migration' from tenant where slug = :'slug' || '-a';
insert into business (tenant_id, legal_name, source)
select id, 'Victim Biz 008', 'migration' from tenant where slug = :'slug' || '-b';

insert into claim_token (tenant_id, business_id, token_hash, expires_at)
select b.tenant_id, b.id, 'tok-a-' || :'slug', now() + interval '1 day'
from business b join tenant t on t.id = b.tenant_id
where t.slug = :'slug' || '-a' and b.legal_name = 'Claimable 008';
insert into claim_token (tenant_id, business_id, token_hash, expires_at)
select b.tenant_id, b.id, 'tok-b-' || :'slug', now() + interval '1 day'
from business b join tenant t on t.id = b.tenant_id
where t.slug = :'slug' || '-b';

insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
select s.tenant_id, 'staff', s.id, 'sess-' || :'slug', now() + interval '1 hour'
from staff_user s where s.email = 'login@s008.test' and s.tenant_id = (select id from tenant where slug = :'slug' || '-a');

select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb,
       (select id::text from staff_user where email = 'login@s008.test')  as login_id,
       (select id::text from staff_user where email = 'lock@s008.test')   as lock_id,
       (select id::text from staff_user where email = 'nine@s008.test')   as nine_id,
       (select id::text from staff_user where email = 'victim@s008.test') as victim_id,
       (select id::text from business_account where email = 'acct@s008.test') as acct_id,
       (select id::text from business where legal_name = 'Claimable 008') as claim_biz_id
\gset

-- [S9] The auth_token one-actor check exists and behaves: both set is refused,
-- either one alone, or neither (an email-addressed invitation), is accepted.
select pg_temp.s008_assert_eq(
  (select count(*) from pg_constraint
   where conrelid = 'auth_token'::regclass and contype = 'c'
     and pg_get_constraintdef(oid) like '%num_nonnulls(staff_id, account_id) <= 1%'), 1,
  '[S9] auth_token carries the num_nonnulls(staff_id, account_id) <= 1 check');
select set_config('t008.ta', :'ta', false), set_config('t008.login_id', :'login_id', false),
       set_config('t008.acct_id', :'acct_id', false), set_config('t008.slug', :'slug', false);
do $t$ begin
  begin
    insert into auth_token (tenant_id, purpose, staff_id, account_id, token_hash, expires_at)
    values (current_setting('t008.ta')::uuid, 'password_reset',
            current_setting('t008.login_id')::uuid, current_setting('t008.acct_id')::uuid,
            'both-' || current_setting('t008.slug'), now() + interval '1 hour');
    raise exception 'FAIL [S9] a token with both staff_id and account_id was accepted';
  exception when check_violation then raise notice 'pass  [S9] a token with both actors is refused';
  end;
  insert into auth_token (tenant_id, purpose, staff_id, token_hash, expires_at)
  values (current_setting('t008.ta')::uuid, 'password_reset', current_setting('t008.login_id')::uuid,
          'staff-' || current_setting('t008.slug'), now() + interval '1 hour');
  insert into auth_token (tenant_id, purpose, account_id, token_hash, expires_at)
  values (current_setting('t008.ta')::uuid, 'password_reset', current_setting('t008.acct_id')::uuid,
          'acct-' || current_setting('t008.slug'), now() + interval '1 hour');
  insert into auth_token (tenant_id, purpose, email, token_hash, expires_at)
  values (current_setting('t008.ta')::uuid, 'staff_invitation', 'invitee@s008.test',
          'none-' || current_setting('t008.slug'), now() + interval '1 hour');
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
-- A direct read of tenant is still closed to the application role: the definer's
-- policy must not leak through to it.
select count(*) as n from tenant \gset direct_tenant_
reset role;
select set_config('app.tenant_id', :'ta', false);
select pg_temp.s008_assert_true(:'rt_n' = '1' and :'rt_rid' = :'ta' and :'rt_rname' = 'S008 A',
  '[F1] resolve_tenant returns the tenant for its slug');
select pg_temp.s008_assert_eq(:'rtmiss_n'::bigint, 0, '[F1] resolve_tenant returns nothing for an unknown slug');
select pg_temp.s008_assert_eq(:'direct_tenant_n'::bigint, 0,
  '[F1] portico_app still cannot read tenant directly');

-- [F2] resolve_staff_login: the row for this tenant's email, nothing for another
-- tenant's, and a foreign tenant argument is refused.
set role portico_app;
select count(*) as n, coalesce(max(id::text), '') as rid, coalesce(max(password_hash), '') as ph
from resolve_staff_login(:'ta'::uuid, 'login@s008.test') \gset rs_
select count(*) as n from resolve_staff_login(:'ta'::uuid, 'victim@s008.test') \gset rsx_
select count(*) as n from staff_user \gset direct_staff_
do $t$ begin
  perform resolve_staff_login(gen_random_uuid(), 'login@s008.test');
  raise exception 'FAIL [F2] a foreign tenant was accepted';
exception when sqlstate '42501' then raise notice 'pass  [F2] resolve_staff_login refuses a foreign tenant';
end $t$;
reset role;
select pg_temp.s008_assert_true(:'rs_n' = '1' and :'rs_rid' = :'login_id' and :'rs_ph' = 'HASH-login@s008.test',
  '[F2] resolve_staff_login returns the staff row');
select pg_temp.s008_assert_eq(:'rsx_n'::bigint, 0, '[F2] resolve_staff_login does not return another tenant''s staff');
select pg_temp.s008_assert_eq(:'direct_staff_n'::bigint, 0, '[F2] portico_app still cannot read staff_user directly');

-- [F3] resolve_business_login and resolve_session, re-owned alongside the rest.
set role portico_app;
select count(*) as n, coalesce(max(id::text), '') as rid from resolve_business_login(:'ta'::uuid, 'acct@s008.test') \gset rb_
select count(*) as n, coalesce(max(staff_id::text), '') as sid, coalesce(max(staff_role), '') as srole
from resolve_session(:'ta'::uuid, 'sess-' || :'slug') \gset rn_
reset role;
select pg_temp.s008_assert_true(:'rb_n' = '1' and :'rb_rid' = :'acct_id',
  '[F3] resolve_business_login returns the account');
select pg_temp.s008_assert_true(:'rn_n' = '1' and :'rn_sid' = :'login_id' and :'rn_srole' = 'staff_admin',
  '[F3] resolve_session returns the session joined to its staff user');

-- [F4] record_login_attempt writes the row (incl. its sequence) and counts failures.
set role portico_app;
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
set role portico_app;
select record_auth_event(:'ta'::uuid, 'auth.login_failed', 'Login@S008.test', '10.8.0.2', '{"reason":"bad_password"}');
do $t$ begin
  perform record_auth_event(current_setting('t008.ta')::uuid, 'auth.not_on_the_list', null, null, null);
  raise exception 'FAIL [F5] an action outside the closed list was accepted';
exception when sqlstate '42501' then raise notice 'pass  [F5] record_auth_event refuses an unlisted action';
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
set role portico_app;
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
set role portico_app;
select record_login_attempt(:'ta'::uuid, 'staff', 'nine@s008.test', false, null) from generate_series(1, 9);
select coalesce(record_staff_login_failure(:'ta'::uuid, :'nine_id'::uuid)::text, 'none') as nine_result \gset
reset role;
select pg_temp.s008_assert_true(
  :'nine_result' = 'none'
  and (select locked_until is null and failed_logins = 11 from staff_user where id = :'nine_id'::uuid),
  '[F7] failed_logins 10 with only 9 window failures does not lock');
set role portico_app;
select record_login_attempt(:'ta'::uuid, 'staff', 'nine@s008.test', false, null);
select record_staff_login_failure(:'ta'::uuid, :'nine_id'::uuid);
reset role;
select pg_temp.s008_assert_true(
  (select locked_until > now() + interval '14 minutes' and failed_logins = 12
   from staff_user where id = :'nine_id'::uuid),
  '[F7] the tenth window failure, with failed_logins past 10, locks');

-- [F7b] A staff id from another tenant does nothing, and a foreign tenant is refused.
set role portico_app;
select coalesce(record_staff_login_failure(:'ta'::uuid, :'victim_id'::uuid)::text, 'none') as victim_result \gset
reset role;
select pg_temp.s008_assert_true(
  :'victim_result' = 'none'
  and (select failed_logins = 0 and locked_until is null from staff_user where id = :'victim_id'::uuid),
  '[F7b] another tenant''s staff row is untouched');

-- [F8] begin_staff_login holds an advisory lock until the transaction ends, and
-- refuses a foreign tenant.
set role portico_app;
do $t$ begin
  perform begin_staff_login(gen_random_uuid(), 'login@s008.test');
  raise exception 'FAIL [F8] a foreign tenant was accepted';
exception when sqlstate '42501' then raise notice 'pass  [F8] begin_staff_login refuses a foreign tenant';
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
select pg_temp.s008_assert_eq(:'lf_n'::bigint, 1, '[F9] list_active_forms lists it');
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

-- [F11] claim_business binds the account, consumes the token, audits; and a
-- consumed token, or another tenant's token, is refused.
set role portico_app;
select count(*) as n, coalesce(max(business_id::text), '') as bid
from claim_business(:'ta'::uuid, 'tok-a-' || :'slug', :'acct_id'::uuid) \gset cb_
reset role;
select pg_temp.s008_assert_true(
  :'cb_n' = '1' and :'cb_bid' = :'claim_biz_id'
  and (select account_id = :'acct_id'::uuid from business where id = :'claim_biz_id'::uuid)
  and (select consumed_at is not null from claim_token where token_hash = 'tok-a-' || :'slug'),
  '[F11] claim_business bound the account and consumed the token');
select pg_temp.s008_assert_true(
  (select count(*) = 1 and bool_and(actor_type = 'business') and bool_and(actor_id = :'acct_id'::uuid)
   from audit_event where tenant_id = :'ta'::uuid and action = 'claim.consumed'),
  '[F11] claim_business wrote the audit row as the claiming business');
set role portico_app;
do $t$ begin
  perform claim_business(current_setting('t008.ta')::uuid, 'tok-a-' || current_setting('t008.slug'),
                         current_setting('t008.acct_id')::uuid);
  raise exception 'FAIL [F11] a consumed token was accepted';
exception when sqlstate '22023' then raise notice 'pass  [F11] a consumed claim token is refused';
end $t$;
do $t$ begin
  perform claim_business(current_setting('t008.ta')::uuid, 'tok-b-' || current_setting('t008.slug'),
                         current_setting('t008.acct_id')::uuid);
  raise exception 'FAIL [F11] another tenant''s token was accepted';
exception when sqlstate '22023' then raise notice 'pass  [F11] another tenant''s claim token is refused';
end $t$;
reset role;
select pg_temp.s008_assert_true(
  (select account_id is null from business where tenant_id = :'tb'::uuid and legal_name = 'Victim Biz 008'),
  '[F11] the other tenant''s business is still unclaimed');

-- ===========================================================================
-- The definer role itself is narrow. Acting as it with tenant A in the session
-- (only a superuser can: it is NOLOGIN), it sees tenant A and nothing else, and
-- it cannot do what no function needs.
-- ===========================================================================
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
