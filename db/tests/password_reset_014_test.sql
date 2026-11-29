-- Proves 014 (and the 990 pin for reset_business_password): a staff_admin makes a one-time reset link for a business owner's account,
-- the owner uses it once to choose a new password, and every session of the account ends.
--   * Every function is exercised AS portico_auth (the one login role that may execute them), with the identity the application would
--     have established (a staff admin for token_issue; nobody for the owner's look-up and reset). Its EFFECT is asserted (rows,
--     counters, audit rows), never just that the call did not error.
--   * Who may issue: staff_admin only (a reviewer, a viewer, a business, nobody and a suspended admin are refused, and nothing is
--     written). What it may issue for: a business of its own tenant with an active, verified account; every other case is ONE
--     refusal (reset_not_available), the same text and SQLSTATE for an unknown id, another tenant's business, an unclaimed business,
--     an unverified account and a suspended one.
--   * The token: stored as its hash only, one open per account, an hour at most (the table enforces the ceiling), used once. It stops
--     working when the account changes under it (address, password, status), when a newer link replaces it, when it expires, and in
--     another tenant. An unknown, expired, used, replaced and wrong-tenant link are the SAME error.
--   * The reset: sets the password and its change time, clears the failure count and the lock, burns the token, revokes every session of
--     THAT account and no other, and audits (auth.password_reset, auth.session_revoked) with ids and counts, never the token or an address.
--   * portico_app can execute none of the three functions' new branches: token_issue and reset_business_password are portico_auth's.
-- The pass count registered in setup.sh, CI and bin/status.sh is exact.
--
-- Self-seeding under a unique slug; pg_temp helpers are only ever called as the privileged role, never under `set role`.
\set ON_ERROR_STOP on

create or replace function pg_temp.p014_true(cond boolean, label text) returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

delete from tenant where slug like 'p014-%';

select 'p014-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'P014 A'), (:'slug' || '-b', 'P014 B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset

insert into staff_user (tenant_id, email, password_hash, display_name, role, status)
values (:'ta'::uuid, 'admin@p014.test',   'H', 'Admin',     'staff_admin',    'active'),
       (:'ta'::uuid, 'review@p014.test',  'H', 'Reviewer',  'staff_reviewer', 'active'),
       (:'ta'::uuid, 'view@p014.test',    'H', 'Viewer',    'staff_viewer',   'active'),
       (:'ta'::uuid, 'gone@p014.test',    'H', 'Suspended', 'staff_admin',    'suspended'),
       (:'tb'::uuid, 'adminb@p014.test',  'H', 'Admin B',   'staff_admin',    'active');

insert into business_account (tenant_id, email, password_hash, status, email_verified_at, failed_logins, locked_until)
values (:'ta'::uuid, 'owner@p014.test',    '$argon2id$old', 'active',    now(), 7, now() + interval '10 minutes'),
       (:'ta'::uuid, 'second@p014.test',   '$argon2id$old', 'active',    now(), 0, null),
       (:'ta'::uuid, 'pending@p014.test',  null,            'pending',   null,  0, null),
       (:'ta'::uuid, 'suspended@p014.test','$argon2id$old', 'suspended', now(), 0, null),
       (:'ta'::uuid, 'chg@p014.test',      '$argon2id$old', 'active',    now(), 0, null),
       (:'ta'::uuid, 'mail@p014.test',     '$argon2id$old', 'active',    now(), 0, null),
       (:'ta'::uuid, 'sus2@p014.test',     '$argon2id$old', 'active',    now(), 0, null),
       (:'ta'::uuid, 'expd@p014.test',     '$argon2id$old', 'active',    now(), 0, null),
       (:'tb'::uuid, 'ownerb@p014.test',   '$argon2id$old', 'active',    now(), 0, null);

select (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'admin@p014.test')   as st_admin,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'review@p014.test')  as st_review,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'view@p014.test')    as st_view,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'gone@p014.test')    as st_gone,
       (select id::text from staff_user where tenant_id = :'tb'::uuid and email = 'adminb@p014.test')  as st_b,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'owner@p014.test')    as ac_owner,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'second@p014.test')   as ac_second,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'pending@p014.test')  as ac_pending,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'suspended@p014.test') as ac_susp,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'chg@p014.test')     as ac_chg,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'mail@p014.test')    as ac_mail,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'sus2@p014.test')    as ac_sus2,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'expd@p014.test')    as ac_expd,
       (select id::text from business_account where tenant_id = :'tb'::uuid and email = 'ownerb@p014.test')  as ac_b \gset

insert into business (tenant_id, account_id, legal_name, contact_email, source)
values (:'ta'::uuid, :'ac_owner'::uuid,   'Owner Co',     'contact-different@p014.test', 'portal'),    -- the contact address is NOT the sign-in address
       (:'ta'::uuid, :'ac_second'::uuid,  'Second Co',    'second@p014.test',  'portal'),
       (:'ta'::uuid, :'ac_pending'::uuid, 'Pending Co',   'pending@p014.test', 'portal'),
       (:'ta'::uuid, :'ac_susp'::uuid,    'Suspended Co', 'suspended@p014.test', 'portal'),
       (:'ta'::uuid, :'ac_chg'::uuid,     'Changed Co',   'chg@p014.test',     'portal'),
       (:'ta'::uuid, :'ac_mail'::uuid,    'Mailbox Co',   'mail@p014.test',    'portal'),
       (:'ta'::uuid, :'ac_sus2'::uuid,    'Suspend2 Co',  'sus2@p014.test',    'portal'),
       (:'ta'::uuid, :'ac_expd'::uuid,    'Expired Co',   'expd@p014.test',    'portal'),
       (:'ta'::uuid, null,                'Unclaimed Co', 'unclaimed@p014.test', 'migration'),
       (:'tb'::uuid, :'ac_b'::uuid,       'Other Tenant Co', 'ownerb@p014.test', 'portal');
select (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Owner Co')     as b_owner,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Second Co')    as b_second,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Pending Co')   as b_pending,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Suspended Co') as b_susp,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Changed Co')   as b_chg,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Mailbox Co')   as b_mail,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Suspend2 Co')  as b_sus2,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Expired Co')   as b_expd,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Unclaimed Co') as b_unclaimed,
       (select id::text from business where tenant_id = :'tb'::uuid and legal_name = 'Other Tenant Co') as b_b \gset

-- Token hashes (64 hex), derived from the slug so reruns never collide.
select encode(digest('r1-'  || :'slug', 'sha256'), 'hex') as h1,
       encode(digest('r2-'  || :'slug', 'sha256'), 'hex') as h2,
       encode(digest('r3-'  || :'slug', 'sha256'), 'hex') as h3,
       encode(digest('r4-'  || :'slug', 'sha256'), 'hex') as h4,
       encode(digest('r5-'  || :'slug', 'sha256'), 'hex') as h5,
       encode(digest('r6-'  || :'slug', 'sha256'), 'hex') as h6,
       encode(digest('r7-'  || :'slug', 'sha256'), 'hex') as h7,
       encode(digest('r8-'  || :'slug', 'sha256'), 'hex') as h8,
       encode(digest('r9-'  || :'slug', 'sha256'), 'hex') as h9,
       encode(digest('rx-'  || :'slug', 'sha256'), 'hex') as hx,
       encode(digest('ry-'  || :'slug', 'sha256'), 'hex') as hy,
       encode(digest('rz-'  || :'slug', 'sha256'), 'hex') as hz,
       encode(digest('s1-'  || :'slug', 'sha256'), 'hex') as s1,
       encode(digest('s2-'  || :'slug', 'sha256'), 'hex') as s2,
       encode(digest('s3-'  || :'slug', 'sha256'), 'hex') as s3,
       encode(digest('s4-'  || :'slug', 'sha256'), 'hex') as s4 \gset

select set_config('t014.' || k, v, false)
from (values
  ('ta', :'ta'), ('tb', :'tb'), ('slug', :'slug'),
  ('st_admin', :'st_admin'), ('st_review', :'st_review'), ('st_view', :'st_view'), ('st_gone', :'st_gone'), ('st_b', :'st_b'),
  ('ac_owner', :'ac_owner'), ('ac_second', :'ac_second'), ('ac_chg', :'ac_chg'), ('ac_mail', :'ac_mail'), ('ac_sus2', :'ac_sus2'), ('ac_expd', :'ac_expd'), ('ac_b', :'ac_b'),
  ('b_owner', :'b_owner'), ('b_second', :'b_second'), ('b_pending', :'b_pending'), ('b_susp', :'b_susp'), ('b_chg', :'b_chg'),
  ('b_mail', :'b_mail'), ('b_sus2', :'b_sus2'), ('b_expd', :'b_expd'), ('b_unclaimed', :'b_unclaimed'), ('b_b', :'b_b'),
  ('h1', :'h1'), ('h2', :'h2'), ('h3', :'h3'), ('h4', :'h4'), ('h5', :'h5'), ('h6', :'h6'), ('h7', :'h7'), ('h8', :'h8'), ('h9', :'h9'),
  ('hx', :'hx'), ('hy', :'hy'), ('hz', :'hz'), ('s1', :'s1'), ('s2', :'s2'), ('s3', :'s3'), ('s4', :'s4')) as t(k, v);

-- Sessions for the account that will be reset (two live, one already revoked) and one for another account of the same tenant.
insert into app_session (tenant_id, actor_type, account_id, token_hash, expires_at)
values (:'ta'::uuid, 'business', :'ac_owner'::uuid,  :'s1', now() + interval '1 hour'),
       (:'ta'::uuid, 'business', :'ac_owner'::uuid,  :'s2', now() + interval '2 hours'),
       (:'ta'::uuid, 'business', :'ac_second'::uuid, :'s4', now() + interval '1 hour');
insert into app_session (tenant_id, actor_type, account_id, token_hash, expires_at, revoked_at)
values (:'ta'::uuid, 'business', :'ac_owner'::uuid,  :'s3', now() + interval '1 hour', now() - interval '1 minute');

-- ===========================================================================
-- Who may issue, and for what (token_issue, purpose 'password_reset'), AS portico_auth
-- ===========================================================================
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false),
       set_config('app.account_id', '', false), set_config('app.staff_id', '', false);

-- [I] A reviewer, a viewer, a suspended admin, a business, nobody, and another tenant's admin are all refused, and nothing is written.
set role portico_auth;
do $t$
declare
  ta uuid := current_setting('t014.ta')::uuid;
  msg text; st text;
begin
  perform set_config('app.actor_type', 'staff', false);
  perform set_config('app.staff_id', current_setting('t014.st_review'), false);
  begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_owner')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'insufficient_role' then
    raise exception 'FAIL [I1] a reviewer issued (or was refused for another reason): % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [I1] a staff_reviewer cannot issue a reset link (insufficient_role, 42501)';

  msg := null; st := null;
  perform set_config('app.staff_id', current_setting('t014.st_view'), false);
  begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_owner')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'insufficient_role' then
    raise exception 'FAIL [I2] a viewer issued (or was refused for another reason): % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [I2] a staff_viewer cannot issue a reset link (insufficient_role, 42501)';

  msg := null; st := null;
  perform set_config('app.staff_id', current_setting('t014.st_gone'), false);
  begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_owner')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'not_authenticated' then
    raise exception 'FAIL [I3] a suspended admin issued (or was refused for another reason): % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [I3] a suspended staff_admin cannot issue a reset link (not_authenticated, 42501)';

  msg := null; st := null;
  perform set_config('app.staff_id', current_setting('t014.st_b'), false);      -- an admin of ANOTHER tenant, in this tenant's context
  begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_owner')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'not_authenticated' then
    raise exception 'FAIL [I4] another tenant''s admin issued here (or was refused for another reason): % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [I4] a staff_admin of another tenant cannot issue a reset link here (not_authenticated, 42501)';

  msg := null; st := null;
  perform set_config('app.actor_type', 'business', false);
  perform set_config('app.staff_id', '', false);
  perform set_config('app.account_id', current_setting('t014.ac_owner'), false);
  begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_owner')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'not_authenticated' then
    raise exception 'FAIL [I5] a business actor issued a reset link for itself (or was refused for another reason): % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [I5] a business actor (the owner itself) cannot issue a reset link (not_authenticated, 42501)';

  msg := null; st := null;
  perform set_config('app.actor_type', '', false);
  perform set_config('app.account_id', '', false);
  begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_owner')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'not_authenticated' then
    raise exception 'FAIL [I6] an anonymous caller issued a reset link (or was refused for another reason): % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [I6] an anonymous caller cannot issue a reset link (not_authenticated, 42501)';
end $t$;
reset role;
select pg_temp.p014_true(not exists (select 1 from auth_token where purpose = 'password_reset' and tenant_id = :'ta'::uuid)
                         and not exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'auth.password_reset_requested'),
  '[I7] none of those attempts wrote a token or an audit row');

-- [R] "Cannot send": ONE refusal (reset_not_available, 22023, the same text) for an unknown id, another tenant's business, an
-- unclaimed business, an account that never verified, and a suspended one.
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st_admin', false);
set role portico_auth;
do $t$
declare
  ta uuid := current_setting('t014.ta')::uuid;
  ids text[] := array[gen_random_uuid()::text, current_setting('t014.b_b'), current_setting('t014.b_unclaimed'), current_setting('t014.b_pending'), current_setting('t014.b_susp')];
  names text[] := array['an unknown id', 'another tenant''s business', 'an unclaimed business', 'an unverified account', 'a suspended account'];
  i int; msg text; st text; seen text := '';
begin
  for i in 1 .. 5 loop
    msg := null; st := null;
    begin perform * from token_issue(ta, 'password_reset', current_setting('t014.h1'), ids[i]::uuid, null);
    exception when others then msg := sqlerrm; st := sqlstate; end;
    if st is distinct from '22023' or msg is distinct from 'reset_not_available' then
      raise exception 'FAIL [R1] % was not the one refusal: % %', names[i], st, coalesce(msg, '(accepted)'); end if;
    seen := seen || st || ':' || msg || ';';
  end loop;
  perform set_config('t014.refusals', seen, false);
  raise notice 'pass  [R1] an unknown id, another tenant''s business, an unclaimed business, an unverified and a suspended account are the same refusal (reset_not_available, 22023)';
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.refusals') = repeat('22023:reset_not_available;', 5),
  '[R2] and the five refusals carry identical text and SQLSTATE (the caller learns nothing about which case it was)');
select pg_temp.p014_true(not exists (select 1 from auth_token where purpose = 'password_reset' and tenant_id in (:'ta'::uuid, :'tb'::uuid)),
  '[R3] no token was written by any of the refusals');

-- [R4] The explicit tenant filters hold WITHOUT row-level security. token_issue scopes to the tenant three times: row-level security (FORCE, and portico_definer
-- does not bypass it), the business filter, and the account filter. Each alone gives another tenant's business the same refusal, so while RLS is on, a change
-- that removes both filters cannot be seen (R1 stays green). This takes RLS out of the picture inside a transaction that is rolled back: the function's owner
-- becomes a BYPASSRLS member of portico_definer, and another tenant's business is asked for. Now only the filters can refuse it.
select 'p014_off_' || substr(md5(random()::text), 1, 10) as roff \gset
begin;
create role :"roff" nologin bypassrls in role portico_definer;
alter function token_issue(uuid, text, text, uuid, citext) owner to :"roff";
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st_admin', false);
set role portico_auth;
do $t$
declare msg text; st text; bypass boolean;
begin
  select r.rolbypassrls into bypass from pg_proc p join pg_roles r on r.oid = p.proowner where p.oid = 'public.token_issue(uuid,text,text,uuid,citext)'::regprocedure;
  if bypass is distinct from true then
    raise exception 'FAIL [R4] the setup did not take row-level security away from token_issue (owner bypassrls: %): the check would prove nothing', bypass; end if;
  begin perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h1'), current_setting('t014.b_b')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  perform set_config('t014.r4', coalesce(st, '(accepted)') || ':' || coalesce(msg, ''), false);
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.r4') = '22023:reset_not_available'
                         and not exists (select 1 from auth_token where purpose = 'password_reset' and account_id = :'ac_b'::uuid),
  '[R4] with row-level security bypassed, another tenant''s business is still refused by the explicit tenant filters (reset_not_available, 22023) and nothing is written');
rollback;

-- ===========================================================================
-- Issuing
-- ===========================================================================
set role portico_auth;
do $t$
declare r record; n int := 0;
begin
  select * into r from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h1'),
                                   current_setting('t014.b_owner')::uuid, null);
  perform set_config('t014.issued_email', r.email::text, false);
  perform set_config('t014.issued_name', r.legal_name, false);
  perform set_config('t014.issued_expires', r.expires_at::text, false);
  perform set_config('t014.issued_id', r.token_id::text, false);
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.issued_email') = 'owner@p014.test',
  '[T1] the address returned is the account''s SIGN-IN address, not the business contact address');
select pg_temp.p014_true(current_setting('t014.issued_name') = 'Owner Co', '[T2] the legal name returned is the business''s');
select pg_temp.p014_true(
  exists (select 1 from auth_token t where t.id = current_setting('t014.issued_id')::uuid and t.token_hash = :'h1'
            and t.purpose = 'password_reset' and t.account_id = :'ac_owner'::uuid and t.staff_id is null
            and t.email = 'owner@p014.test' and t.consumed_at is null and t.tenant_id = :'ta'::uuid)
  and (select count(*) from auth_token where token_hash = :'h1') = 1,
  '[T3] the token is stored as its hash, bound to the account and its sign-in address, open, in this tenant');
select pg_temp.p014_true(
  (select t.expires_at - t.created_at from auth_token t where t.id = current_setting('t014.issued_id')::uuid) = interval '1 hour'
  and current_setting('t014.issued_expires')::timestamptz = (select t.expires_at from auth_token t where t.id = current_setting('t014.issued_id')::uuid),
  '[T4] the link lives exactly one hour, and the expiry returned is the one stored');
select pg_temp.p014_true(
  (select count(*) from audit_event where tenant_id = :'ta'::uuid and action = 'auth.password_reset_requested'
     and entity_type = 'business_account' and entity_id = :'ac_owner'::uuid and actor_type = 'staff' and actor_id = :'st_admin'::uuid) = 1
  and (select array_agg(k order by k) from audit_event e, jsonb_object_keys(e.after) k
        where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset_requested') = array['business_id', 'expires_at', 'staff_id', 'via']
  and (select e.after->>'staff_id' from audit_event e where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset_requested') = :'st_admin'
  and (select e.after->>'via' from audit_event e where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset_requested') = 'staff',
  '[T5] one auth.password_reset_requested row, written AS the admin (actor_type staff, actor_id), naming the admin and the business, with exactly via, staff_id, business_id and expires_at');
select pg_temp.p014_true(
  not exists (select 1 from audit_event e where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset_requested'
              and (e.after::text like '%' || :'h1' || '%' or e.after::text ilike '%@p014.test%' or e.before is not null)),
  '[T6] the audit row holds neither the token hash nor any address');

-- A second link retires the first; one open per account.
select set_config('app.staff_id', :'st_admin', false);
set role portico_auth;
do $t$ begin
  perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h2'), current_setting('t014.b_owner')::uuid, null);
end $t$;
reset role;
select pg_temp.p014_true(
  (select count(*) from auth_token where account_id = :'ac_owner'::uuid and purpose = 'password_reset' and consumed_at is null) = 1
  and (select consumed_at is not null from auth_token where token_hash = :'h1')
  and (select consumed_at is null from auth_token where token_hash = :'h2'),
  '[T7] a new link retires the old one: exactly one open reset token per account');

-- The one-hour ceiling is a table rule, not only the function's habit.
do $t$
declare st text;
begin
  begin
    insert into auth_token (tenant_id, purpose, account_id, email, token_hash, expires_at)
    values (current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.ac_second')::uuid, 'second@p014.test',
            current_setting('t014.hx'), now() + interval '2 hours');
  exception when check_violation then st := sqlstate; end;
  if st is distinct from '23514' then raise exception 'FAIL [T8] a two-hour reset token was stored'; end if;
  raise notice 'pass  [T8] the table refuses a reset token that lives longer than an hour (23514)';
end $t$;
select pg_temp.p014_true(
  exists (select 1 from pg_constraint where conname = 'auth_token_reset_expiry_max_1h' and conrelid = 'public.auth_token'::regclass),
  '[T9] the ceiling is the named constraint auth_token_reset_expiry_max_1h');

-- ===========================================================================
-- The look-up (token_consume, consume := false) and its refusals, AS portico_auth, as nobody (the owner has no session)
-- ===========================================================================
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
set role portico_auth;
do $t$
declare ta uuid := current_setting('t014.ta')::uuid; r record; msg text; st text;
begin
  select * into r from token_consume(ta, 'password_reset', current_setting('t014.h2'), false);
  if r.email::text is distinct from 'owner@p014.test' or r.account_exists is not true or r.business_id is not null or r.legal_name is not null then
    raise exception 'FAIL [L1] the look-up of a good link answered % % % %', r.business_id, r.legal_name, r.email, r.account_exists; end if;
  raise notice 'pass  [L1] the look-up of a good link answers, and names no business';

  begin perform * from token_consume(ta, 'password_reset', current_setting('t014.h2'), true);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '22023' or msg is distinct from 'token_purpose_invalid' then
    raise exception 'FAIL [L2] token_consume could CONSUME a reset token: % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [L2] token_consume refuses to consume a reset token (only reset_business_password burns one)';

  msg := null; st := null;
  begin perform * from token_consume(ta, 'password_reset', current_setting('t014.h1'), false);   -- replaced by the newer link
  exception when others then msg := sqlerrm; st := sqlstate; end;
  perform set_config('t014.l_replaced', coalesce(st, '') || ':' || coalesce(msg, ''), false);
  msg := null; st := null;
  begin perform * from token_consume(ta, 'password_reset', repeat('a', 64), false);               -- unknown
  exception when others then msg := sqlerrm; st := sqlstate; end;
  perform set_config('t014.l_unknown', coalesce(st, '') || ':' || coalesce(msg, ''), false);
  msg := null; st := null;
  begin perform * from token_consume(current_setting('t014.tb')::uuid, 'password_reset', current_setting('t014.h2'), false);   -- right link, other tenant
  exception when others then msg := sqlerrm; st := sqlstate; end;
  perform set_config('t014.l_other_tenant', coalesce(st, '') || ':' || coalesce(msg, ''), false);
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.l_replaced') = '22023:token_invalid'
                         and current_setting('t014.l_unknown') = '22023:token_invalid'
                         and current_setting('t014.l_other_tenant') = '42501:tenant_mismatch',
  '[L3] a replaced link and an unknown link are the same error (token_invalid, 22023); naming another tenant than the session''s is refused (tenant_mismatch)');
select pg_temp.p014_true((select consumed_at is null from auth_token where token_hash = :'h2'),
  '[L4] looking a link up consumed nothing');

-- ===========================================================================
-- Completing: reset_business_password, AS portico_auth, as nobody
-- ===========================================================================
-- Refused before anything is touched: a password hash that is not Argon2id (empty, plain text), a malformed token hash.
set role portico_auth;
do $t$
declare ta uuid := current_setting('t014.ta')::uuid; msg text; st text; seen text := ''; i int;
  bad text[] := array['', 'correct horse battery staple', '$bcrypt$x', '$argon2i$x'];
begin
  for i in 1 .. 4 loop
    msg := null; st := null;
    begin perform reset_business_password(ta, current_setting('t014.h2'), bad[i], null, null);
    exception when others then msg := sqlerrm; st := sqlstate; end;
    seen := seen || coalesce(st, '') || ':' || coalesce(msg, '') || ';';
  end loop;
  msg := null; st := null;
  begin perform reset_business_password(ta, current_setting('t014.h2'), null, null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  seen := seen || coalesce(st, '') || ':' || coalesce(msg, '') || ';';
  msg := null; st := null;
  begin perform reset_business_password(ta, 'not-a-hash', '$argon2id$new', null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  seen := seen || coalesce(st, '') || ':' || coalesce(msg, '') || ';';
  perform set_config('t014.refused_hashes', seen, false);
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.refused_hashes') = repeat('22023:password_hash_invalid;', 5) || '22023:token_invalid;',
  '[C1] a password hash that is not Argon2id (empty, plain, null, another scheme) is refused, and a malformed token hash is just an invalid link');
select pg_temp.p014_true(
  (select consumed_at is null from auth_token where token_hash = :'h2')
  and (select password_hash = '$argon2id$old' from business_account where id = :'ac_owner'::uuid),
  '[C2] and those refusals left the link open and the password as it was');

-- The reset itself.
set role portico_auth;
do $t$
declare r uuid;
begin
  -- the owner's own request: its address and browser go in and come out on both audit rows [C13]. The password_changed_at it sets must be the moment of the
  -- change, not the start of this transaction: t0 is taken, time passes, then the reset runs [C14].
  perform set_config('t014.t0', now()::text, false);
  perform pg_sleep(0.05);
  r := reset_business_password(current_setting('t014.ta')::uuid, current_setting('t014.h2'), '$argon2id$v=19$new-owner', '203.0.113.9'::inet, 'ResetBrowser/1.0 (test)');
  perform set_config('t014.reset_account', r::text, false);
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.reset_account') = :'ac_owner', '[C3] the reset returns the id of the account the link was bound to');
select pg_temp.p014_true(
  (select a.password_hash = '$argon2id$v=19$new-owner' and a.password_changed_at is not null and a.password_changed_at > now() - interval '1 minute'
          and a.failed_logins = 0 and a.locked_until is null
   from business_account a where a.id = :'ac_owner'::uuid),
  '[C4] the password is the new one, its change time is set, and the failure count and the lock are cleared');
select pg_temp.p014_true(
  (select consumed_at is not null from auth_token where token_hash = :'h2')
  and not exists (select 1 from auth_token where account_id = :'ac_owner'::uuid and purpose = 'password_reset' and consumed_at is null),
  '[C5] the link is burned');
select pg_temp.p014_true(
  (select count(*) from app_session where account_id = :'ac_owner'::uuid and revoked_at is null) = 0
  and (select count(*) from app_session where account_id = :'ac_owner'::uuid and revoked_at is not null) = 3
  and (select revoked_at is null from app_session where token_hash = :'s4')
  and (select revoked_at < now() - interval '30 seconds' from app_session where token_hash = :'s3'),
  '[C6] every live session of the account ended; the other account''s session and the already-revoked one were not touched');
select pg_temp.p014_true(
  (select password_hash = '$argon2id$old' from business_account where id = :'ac_second'::uuid)
  and (select count(*) from business_account where password_hash = '$argon2id$v=19$new-owner') = 1,
  '[C7] no other account''s password changed');
select pg_temp.p014_true(
  (select count(*) from audit_event where tenant_id = :'ta'::uuid and action = 'auth.password_reset' and entity_id = :'ac_owner'::uuid
     and entity_type = 'business_account' and actor_type = 'system') = 1
  and (select array_agg(k order by k) from audit_event e, jsonb_object_keys(e.after) k
        where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset') = array['sessions_revoked', 'token_id', 'via']
  and (select (e.after->>'sessions_revoked')::int from audit_event e where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset') = 2
  and (select e.after->>'token_id' from audit_event e where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset')
        = (select id::text from auth_token where token_hash = :'h2'),
  '[C8] one auth.password_reset row, with exactly via, token_id and the number of sessions ended (2)');
select pg_temp.p014_true(
  (select count(*) from audit_event where tenant_id = :'ta'::uuid and action = 'auth.session_revoked'
     and after->>'reason' = 'password_reset' and (after->>'count')::int = 2 and after->>'scope' = 'all' and after->>'account_id' = :'ac_owner') = 1,
  '[C9] one auth.session_revoked row records the two sessions the reset ended');
select pg_temp.p014_true(
  not exists (select 1 from audit_event e where e.tenant_id = :'ta'::uuid and e.action in ('auth.password_reset', 'auth.session_revoked', 'auth.password_reset_requested')
              and (e.after::text like '%' || :'h2' || '%' or e.after::text like '%' || :'h1' || '%' or e.after::text ilike '%@p014.test%'
                   or e.after::text like '%argon2%' or e.after::text ilike '%new-owner%')),
  '[C10] no audit row holds a token hash, an address or a password hash');

-- Forensics: the owner's address and browser are on BOTH rows the reset writes.
select pg_temp.p014_true(
  (select count(*) from audit_event e
   where e.tenant_id = :'ta'::uuid and e.action = 'auth.password_reset' and e.entity_id = :'ac_owner'::uuid
     and e.ip = '203.0.113.9'::inet and e.user_agent = 'ResetBrowser/1.0 (test)') = 1
  and (select count(*) from audit_event e
   where e.tenant_id = :'ta'::uuid and e.action = 'auth.session_revoked' and e.after->>'reason' = 'password_reset' and e.after->>'account_id' = :'ac_owner'
     and e.ip = '203.0.113.9'::inet and e.user_agent = 'ResetBrowser/1.0 (test)') = 1,
  '[C13] both audit rows the reset wrote (auth.password_reset and auth.session_revoked) carry the owner''s address and browser');
select pg_temp.p014_true(
  (select a.password_changed_at > current_setting('t014.t0')::timestamptz from business_account a where a.id = :'ac_owner'::uuid),
  '[C14] password_changed_at is the moment of the change (clock_timestamp), not the start of the transaction: a session issued after the transaction began is still older than it');

-- Once only.
set role portico_auth;
do $t$
declare msg text; st text;
begin
  begin perform reset_business_password(current_setting('t014.ta')::uuid, current_setting('t014.h2'), '$argon2id$second-use', null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '22023' or msg is distinct from 'token_invalid' then
    raise exception 'FAIL [C11] a used link worked again: % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [C11] a used link is refused (token_invalid, 22023)';
end $t$;
reset role;
select pg_temp.p014_true((select password_hash = '$argon2id$v=19$new-owner' from business_account where id = :'ac_owner'::uuid),
  '[C12] and the second use changed nothing');

-- ===========================================================================
-- A link stops working when the account changes under it (all checked from the CURRENT state, by any route)
-- ===========================================================================
-- (a) the password was changed since the link was issued
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st_admin', false);
set role portico_auth;
do $t$ begin perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h3'), current_setting('t014.b_chg')::uuid, null); end $t$;
reset role;
update business_account set password_hash = '$argon2id$changed-elsewhere', password_changed_at = clock_timestamp() where id = :'ac_chg'::uuid;
-- (b) the account's address was changed since the link was issued
select set_config('app.staff_id', :'st_admin', false);
set role portico_auth;
do $t$ begin perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h4'), current_setting('t014.b_mail')::uuid, null); end $t$;
reset role;
update business_account set email = 'moved@p014.test' where id = :'ac_mail'::uuid;
-- (c) the account was suspended since the link was issued
set role portico_auth;
do $t$ begin perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h5'), current_setting('t014.b_sus2')::uuid, null); end $t$;
reset role;
update business_account set status = 'suspended' where id = :'ac_sus2'::uuid;
-- (d) the link expired (made in the past; the table requires expires_at > created_at)
insert into auth_token (tenant_id, purpose, account_id, email, token_hash, created_at, expires_at)
values (:'ta'::uuid, 'password_reset', :'ac_expd'::uuid, 'expd@p014.test', :'h6', now() - interval '3 hours', now() - interval '2 hours');

select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
set role portico_auth;
do $t$
declare ta uuid := current_setting('t014.ta')::uuid; i int; msg text; st text; seen_l text := ''; seen_r text := '';
  hs text[] := array[current_setting('t014.h3'), current_setting('t014.h4'), current_setting('t014.h5'), current_setting('t014.h6')];
begin
  for i in 1 .. 4 loop
    msg := null; st := null;
    begin perform * from token_consume(ta, 'password_reset', hs[i], false);
    exception when others then msg := sqlerrm; st := sqlstate; end;
    seen_l := seen_l || coalesce(st, '') || ':' || coalesce(msg, '(accepted)') || ';';
    msg := null; st := null;
    begin perform reset_business_password(ta, hs[i], '$argon2id$attempt', null, null);
    exception when others then msg := sqlerrm; st := sqlstate; end;
    seen_r := seen_r || coalesce(st, '') || ':' || coalesce(msg, '(accepted)') || ';';
  end loop;
  perform set_config('t014.dead_lookup', seen_l, false);
  perform set_config('t014.dead_reset', seen_r, false);
end $t$;
reset role;
select pg_temp.p014_true(current_setting('t014.dead_lookup') = repeat('22023:token_invalid;', 4),
  '[D1] the look-up refuses a link whose account''s password changed, whose address changed, who was suspended, and one that expired: all token_invalid');
select pg_temp.p014_true(current_setting('t014.dead_reset') = repeat('22023:token_invalid;', 4),
  '[D2] and the reset refuses the same four, with the same error');
select pg_temp.p014_true(
  (select password_hash = '$argon2id$changed-elsewhere' from business_account where id = :'ac_chg'::uuid)
  and (select count(*) from business_account where id in (:'ac_mail'::uuid, :'ac_sus2'::uuid, :'ac_expd'::uuid) and password_hash = '$argon2id$old') = 3,
  '[D3] none of those attempts changed a password');
select pg_temp.p014_true(
  (select count(*) from auth_token where token_hash in (:'h3', :'h4', :'h5', :'h6') and consumed_at is null) = 4,
  '[D4] and none of them burned the dead link either (nothing was written)');

-- Another tenant's context cannot use this tenant's LIVE link (same hash, wrong tenant), neither by being tenant B nor by naming tenant A.
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st_admin', false);
set role portico_auth;
do $t$ begin perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.h7'), current_setting('t014.b_second')::uuid, null); end $t$;
reset role;
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.tenant_id', :'tb', false);
set role portico_auth;
do $t$
declare msg text; st text;
begin
  begin perform reset_business_password(current_setting('t014.tb')::uuid, current_setting('t014.h7'), '$argon2id$cross-tenant', null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '22023' or msg is distinct from 'token_invalid' then
    raise exception 'FAIL [D5] tenant B used tenant A''s live link: % %', st, coalesce(msg, '(accepted)'); end if;
  msg := null; st := null;
  begin perform * from token_consume(current_setting('t014.tb')::uuid, 'password_reset', current_setting('t014.h7'), false);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '22023' or msg is distinct from 'token_invalid' then
    raise exception 'FAIL [D5] tenant B looked up tenant A''s live link: % %', st, coalesce(msg, '(accepted)'); end if;
  msg := null; st := null;
  begin perform reset_business_password(current_setting('t014.ta')::uuid, current_setting('t014.h7'), '$argon2id$cross-tenant', null, null);   -- naming A while the context is B
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg is distinct from 'tenant_mismatch' then
    raise exception 'FAIL [D5] a call naming tenant A under tenant B''s context was not tenant_mismatch: % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [D5] a LIVE link of tenant A cannot be used in tenant B''s context (token_invalid), nor by naming tenant A from tenant B''s (tenant_mismatch)';
end $t$;
reset role;
select set_config('app.tenant_id', :'ta', false);
select pg_temp.p014_true(
  (select password_hash = '$argon2id$old' from business_account where id = :'ac_second'::uuid)
  and (select consumed_at is null from auth_token where token_hash = :'h7'),
  '[D6] and tenant A''s account is unchanged and its link was neither used nor burned');

-- ===========================================================================
-- Privileges and the existing purposes
-- ===========================================================================
-- portico_app cannot call any of it (the request path holds none of the three).
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st_admin', false);
set role portico_app;
do $t$
declare msg text; st text;
begin
  begin perform reset_business_password(current_setting('t014.ta')::uuid, current_setting('t014.hy'), '$argon2id$app', null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for function reset_business_password%' then
    raise exception 'FAIL [P1] portico_app called reset_business_password: % %', st, coalesce(msg, '(accepted)'); end if;
  msg := null; st := null;
  begin perform * from token_issue(current_setting('t014.ta')::uuid, 'password_reset', current_setting('t014.hy'), current_setting('t014.b_second')::uuid, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '42501' or msg not like 'permission denied for function token_issue%' then
    raise exception 'FAIL [P1] portico_app, with a staff admin identity of its own choosing, issued a reset link: % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [P1] portico_app, even with an admin identity it set itself, can call neither reset_business_password nor token_issue (42501)';
end $t$;
reset role;
select pg_temp.p014_true(
  not has_function_privilege('portico_app', 'reset_business_password(uuid,text,text,inet,text)', 'execute')
  and has_function_privilege('portico_auth', 'reset_business_password(uuid,text,text,inet,text)', 'execute')
  and not has_function_privilege('public', 'reset_business_password(uuid,text,text,inet,text)', 'execute')
  and exists (select 1 from role_execute_pin where role_name = 'portico_auth' and signature = 'reset_business_password(uuid,text,text,inet,text)')
  and not exists (select 1 from role_execute_pin where role_name = 'portico_app' and signature = 'reset_business_password(uuid,text,text,inet,text)')
  and to_regprocedure('reset_business_password(uuid,text,text)') is null,                  -- no older overload is left behind
  '[P2] reset_business_password is pinned to portico_auth alone (and executable by no one else), and exists in one signature only');
select pg_temp.p014_true(
  (select pg_get_userbyid(p.proowner) = 'portico_definer' and p.prosecdef and 'search_path=pg_catalog, public, pg_temp' = any (p.proconfig)
   from pg_proc p where p.oid = 'reset_business_password(uuid,text,text,inet,text)'::regprocedure),
  '[P3] reset_business_password is a security definer owned by portico_definer with the pinned search_path');
select pg_temp.p014_true(
  has_column_privilege('portico_definer', 'business_account', 'password_hash', 'update')
  and has_column_privilege('portico_definer', 'business_account', 'password_changed_at', 'update')
  and not has_column_privilege('portico_definer', 'business_account', 'email', 'update')
  and not has_column_privilege('portico_definer', 'business_account', 'tenant_id', 'update')
  and not has_column_privilege('portico_app', 'business_account', 'password_hash', 'update'),
  '[P4] the definer may update the password and its change time and not the address or the tenant; the request path may update neither');

-- The two older purposes still work with the replaced bodies: a reviewer invites a claim, an anonymous resend reaches nothing, an
-- unknown purpose is refused.
insert into business (tenant_id, legal_name, contact_email, source)
values (:'ta'::uuid, 'Claim Regression Co', 'claim-regression@p014.test', 'migration');
select set_config('app.staff_id', :'st_review', false),
       set_config('t014.b_claim', (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Regression Co'), false);
set role portico_auth;
do $t$
declare r record; msg text; st text;
begin
  select * into r from token_issue(current_setting('t014.ta')::uuid, 'claim_invitation', current_setting('t014.hz'),
    current_setting('t014.b_claim')::uuid, null);
  if r.email::text is distinct from 'claim-regression@p014.test' or r.expires_at < now() + interval '23 hours' then
    raise exception 'FAIL [O1] a reviewer''s claim invitation changed shape: % %', r.email, r.expires_at; end if;
  raise notice 'pass  [O1] a reviewer can still issue a claim invitation (24 hours, bound to the contact address)';

  perform set_config('app.actor_type', '', false);
  perform set_config('app.staff_id', '', false);
  if exists (select 1 from token_issue(current_setting('t014.ta')::uuid, 'email_verification', current_setting('t014.hx'), null, 'nobody@p014.test')) then
    raise exception 'FAIL [O2] an anonymous resend for an unknown address returned a row'; end if;
  raise notice 'pass  [O2] an anonymous verification resend for an unknown address still returns nothing';

  begin perform * from token_issue(current_setting('t014.ta')::uuid, 'staff_invitation', current_setting('t014.hx'), null, null);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '22023' or msg is distinct from 'token_purpose_invalid' then
    raise exception 'FAIL [O3] an unknown purpose was not refused: % %', st, coalesce(msg, '(accepted)'); end if;
  begin perform * from token_consume(current_setting('t014.ta')::uuid, 'staff_invitation', current_setting('t014.hx'), false);
  exception when others then msg := sqlerrm; st := sqlstate; end;
  if st is distinct from '22023' or msg is distinct from 'token_purpose_invalid' then
    raise exception 'FAIL [O3] token_consume accepted an unknown purpose: % %', st, coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [O3] a purpose neither function knows is token_purpose_invalid in both';
end $t$;
reset role;
select pg_temp.p014_true(
  (select count(*) from claim_token where token_hash = :'hz' and recipient_email = 'claim-regression@p014.test') = 1
  and exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'claim.invited' and after->>'invited_by_staff_id' = :'st_review'),
  '[O4] the claim invitation wrote its claim_token and its claim.invited row as before');

-- The index the status read leans on, and the constraint's validation (the pre-check that names the offending rows runs in rollback_014_check.sh, where a
-- database can be made to fail the file: psql cannot read the error of a file that aborts its own transaction).
select pg_temp.p014_true(
  exists (select 1 from pg_indexes where schemaname = 'public' and tablename = 'auth_token' and indexname = 'auth_token_account_purpose_created_idx'
            and indexdef like '%(account_id, purpose, created_at DESC)%'),
  '[X1] the status read''s index exists: auth_token (account_id, purpose, created_at desc)');
select pg_temp.p014_true(
  (select convalidated from pg_constraint where conname = 'auth_token_reset_expiry_max_1h' and conrelid = 'public.auth_token'::regclass),
  '[X2] the one-hour constraint is VALIDATED (it was added NOT VALID and validated behind a count of the offending rows)');

-- [L] reset_business_password waits at most three seconds for a lock (begin_business_login and begin_staff_login do the same): a sign-in that holds the account's lock and
-- never lets go must not hold every reset behind it for ever. (The behaviour itself, with a lock held, is PasswordResetRaceTests.)
select pg_temp.p014_true(
  exists (select 1 from pg_proc where oid = 'public.reset_business_password(uuid,text,text,inet,text)'::regprocedure and 'lock_timeout=3s' = any (proconfig)),
  '[L1] reset_business_password has lock_timeout=3s');

-- 014 is re-runnable: applying it again changes no function body and no ACL.
select md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, '') || ':' || md5(p.prosrc), ',' order by p.oid::regprocedure::text)) as ap_before
from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef \gset
\ir ../migrations/014_password_reset.sql
\ir ../migrations/990_role_grants.sql
select md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, '') || ':' || md5(p.prosrc), ',' order by p.oid::regprocedure::text)) as ap_after
from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef \gset
select pg_temp.p014_true(:'ap_before' = :'ap_after', '[A1] re-applying 014 and 990 changes no function body and no ACL (idempotent)');
