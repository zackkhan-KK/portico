-- Proves 010: server-side sessions, one-time tokens and business sign-in, through narrow definer
-- functions. Every function is exercised AS portico_app against real fixture rows and its EFFECT is
-- asserted; every definer policy 010 adds is exercised AS portico_definer with tenant A in the session
-- (reads, inserts and unfiltered updates of tenant B rows), each denial with a tenant A control.
--
-- NOT YET RUN: written while Docker was down. The pass count registered in setup.sh, CI and bin/status.sh
-- is a static count and must be confirmed on the first run.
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

insert into staff_user (tenant_id, email, password_hash, display_name, role, failed_logins, locked_until)
values (:'ta'::uuid, 'staff1@s010.test', 'H', 'Staff One', 'staff_reviewer', 4, now() + interval '5 minutes'),
       (:'ta'::uuid, 'staff2@s010.test', 'H', 'Staff Two', 'staff_viewer', 0, null),
       (:'tb'::uuid, 'staffb@s010.test', 'H', 'Staff B',   'staff_admin',  0, null);
update staff_user set status = 'suspended' where tenant_id = :'ta'::uuid and email = 'staff2@s010.test';

insert into business_account (tenant_id, email, password_hash, status, email_verified_at, failed_logins)
values (:'ta'::uuid, 'ok@s010.test',   '$argon2id$x', 'active',    now(), 3),
       (:'ta'::uuid, 'unv@s010.test',  '$argon2id$x', 'pending',   null,  0),
       (:'ta'::uuid, 'sus@s010.test',  '$argon2id$x', 'suspended', now(), 0),
       (:'ta'::uuid, 'lock@s010.test', '$argon2id$x', 'active',    now(), 9),
       (:'ta'::uuid, 'nine@s010.test', '$argon2id$x', 'active',    now(), 8),
       (:'tb'::uuid, 'b@s010.test',    '$argon2id$x', 'active',    now(), 0);

insert into business (tenant_id, legal_name, contact_email, source)
values (:'ta'::uuid, 'Claim Co A',   'owner-a@s010.test', 'migration'),
       (:'ta'::uuid, 'Claim Co A2',  'owner-a2@s010.test', 'migration'),
       (:'ta'::uuid, 'Claimed Co',   'owner-c@s010.test', 'migration'),
       (:'tb'::uuid, 'Claim Co B',   'owner-b@s010.test', 'migration');

select (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'staff1@s010.test') as st1,
       (select id::text from staff_user where tenant_id = :'ta'::uuid and email = 'staff2@s010.test') as st2,
       (select id::text from staff_user where tenant_id = :'tb'::uuid and email = 'staffb@s010.test') as stb,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'ok@s010.test')   as acc_ok,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'unv@s010.test')  as acc_unv,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'sus@s010.test')  as acc_sus,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'lock@s010.test') as acc_lock,
       (select id::text from business_account where tenant_id = :'ta'::uuid and email = 'nine@s010.test') as acc_nine,
       (select id::text from business_account where tenant_id = :'tb'::uuid and email = 'b@s010.test')    as acc_b,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co A')  as biz_a,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claim Co A2') as biz_a2,
       (select id::text from business where tenant_id = :'ta'::uuid and legal_name = 'Claimed Co')  as biz_c,
       (select id::text from business where tenant_id = :'tb'::uuid and legal_name = 'Claim Co B')  as biz_b \gset
update business set account_id = :'acc_ok'::uuid where id = :'biz_c'::uuid;

-- Hashes (64 hex), all derived from the slug so reruns never collide.
select encode(digest('h1-'  || :'slug', 'sha256'), 'hex') as h_staff,
       encode(digest('h2-'  || :'slug', 'sha256'), 'hex') as h_biz,
       encode(digest('h3-'  || :'slug', 'sha256'), 'hex') as h_staffb,
       encode(digest('h4-'  || :'slug', 'sha256'), 'hex') as h_tok1,
       encode(digest('h5-'  || :'slug', 'sha256'), 'hex') as h_tok2,
       encode(digest('h6-'  || :'slug', 'sha256'), 'hex') as h_tok_b,
       encode(digest('h7-'  || :'slug', 'sha256'), 'hex') as h_tok_exp,
       encode(digest('h8-'  || :'slug', 'sha256'), 'hex') as h_ver,
       encode(digest('h9-'  || :'slug', 'sha256'), 'hex') as h_tok_c,
       encode(digest('h10-' || :'slug', 'sha256'), 'hex') as h_sess_exp,
       encode(digest('h11-' || :'slug', 'sha256'), 'hex') as h_sess_idle \gset

-- Tenant B rows in every table the walls are tested on, so "reads zero of B" is not vacuous.
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
values (:'tb'::uuid, 'staff', :'stb'::uuid, :'h_staffb', now() + interval '1 hour');
insert into auth_token (tenant_id, purpose, account_id, token_hash, expires_at)
values (:'ta'::uuid, 'email_verification', :'acc_unv'::uuid, :'h_ver', now() + interval '1 day'),
       (:'tb'::uuid, 'email_verification', :'acc_b'::uuid, encode(digest('hb-' || :'slug', 'sha256'), 'hex'), now() + interval '1 day');
insert into claim_token (tenant_id, business_id, token_hash, expires_at)
values (:'tb'::uuid, :'biz_b'::uuid, :'h_tok_b', now() + interval '1 day'),
       (:'ta'::uuid, :'biz_a2'::uuid, :'h_tok_exp', now() - interval '1 hour'),
       (:'ta'::uuid, :'biz_c'::uuid, :'h_tok_c', now() + interval '1 day');

select set_config('t010.ta', :'ta', false), set_config('t010.tb', :'tb', false), set_config('t010.slug', :'slug', false),
       set_config('t010.st1', :'st1', false), set_config('t010.st2', :'st2', false), set_config('t010.stb', :'stb', false),
       set_config('t010.acc_ok', :'acc_ok', false), set_config('t010.acc_unv', :'acc_unv', false),
       set_config('t010.acc_sus', :'acc_sus', false), set_config('t010.acc_lock', :'acc_lock', false),
       set_config('t010.acc_nine', :'acc_nine', false), set_config('t010.acc_b', :'acc_b', false),
       set_config('t010.biz_a', :'biz_a', false), set_config('t010.biz_a2', :'biz_a2', false),
       set_config('t010.biz_c', :'biz_c', false), set_config('t010.biz_b', :'biz_b', false),
       set_config('t010.h_staff', :'h_staff', false), set_config('t010.h_biz', :'h_biz', false),
       set_config('t010.h_tok1', :'h_tok1', false), set_config('t010.h_tok2', :'h_tok2', false),
       set_config('t010.h_tok_b', :'h_tok_b', false), set_config('t010.h_tok_exp', :'h_tok_exp', false),
       set_config('t010.h_ver', :'h_ver', false), set_config('t010.h_tok_c', :'h_tok_c', false),
       set_config('t010.h_staffb', :'h_staffb', false);

select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false),
       set_config('app.account_id', '', false), set_config('app.staff_id', '', false);

-- ===========================================================================
-- session_create: identity comes from the verified context the app set, never a parameter
-- ===========================================================================
select set_config('app.actor_type', 'staff', false), set_config('app.staff_id', :'st1', false);
set role portico_app;
select count(*) as n from session_create(:'ta'::uuid, :'h_staff', '10.1.0.1', 'agent') \gset sc1_
reset role;
select pg_temp.s010_true(:'sc1_n' = '1'
  and exists (select 1 from app_session where tenant_id = :'ta'::uuid and token_hash = :'h_staff' and actor_type = 'staff'
                and staff_id = :'st1'::uuid and account_id is null and revoked_at is null and expires_at > now() + interval '7 hours'),
  '[SC1] session_create issued a staff session for the context actor');
select pg_temp.s010_true(
  (select failed_logins = 0 and locked_until is null and last_login_at is not null from staff_user where id = :'st1'::uuid),
  '[SC1] session_create reset the staff sign-in counters');

select set_config('app.actor_type', 'business', false), set_config('app.staff_id', '', false), set_config('app.account_id', :'acc_ok', false);
set role portico_app;
select count(*) as n from session_create(:'ta'::uuid, :'h_biz', null, null) \gset sc2_
reset role;
select pg_temp.s010_true(:'sc2_n' = '1'
  and exists (select 1 from app_session where tenant_id = :'ta'::uuid and token_hash = :'h_biz' and actor_type = 'business'
                and account_id = :'acc_ok'::uuid and staff_id is null),
  '[SC2] session_create issued a business session for the context actor');
select pg_temp.s010_true(
  (select failed_logins = 0 and last_login_at is not null from business_account where id = :'acc_ok'::uuid),
  '[SC2] session_create reset the business sign-in counters');

-- Refusals, by exact message. The context is the ONLY identity input.
set role portico_app;
do $t$
declare c record; msg text;
  ta text := current_setting('t010.ta'); slug text := current_setting('t010.slug');
  good text := encode(digest('refuse-' || current_setting('t010.slug'), 'sha256'), 'hex');
begin
  for c in select * from (values
    ('no actor',                        '',         '',                              '',                              ta, good,   'not_authenticated'),
    ('staff actor without a staff id',  'staff',    '',                              '',                              ta, good,   'not_authenticated'),
    ('suspended staff',                 'staff',    current_setting('t010.st2'),     '',                              ta, good,   'not_authenticated'),
    ('another tenant''s staff id',      'staff',    current_setting('t010.stb'),     '',                              ta, good,   'not_authenticated'),
    ('business actor without account',  'business', '',                              '',                              ta, good,   'not_authenticated'),
    ('unverified business account',     'business', '',                              current_setting('t010.acc_unv'), ta, good,   'not_authenticated'),
    ('suspended business account',      'business', '',                              current_setting('t010.acc_sus'), ta, good,   'not_authenticated'),
    ('another tenant''s account',       'business', '',                              current_setting('t010.acc_b'),   ta, good,   'not_authenticated'),
    ('a foreign tenant argument',       'staff',    current_setting('t010.st1'),     '',                              gen_random_uuid()::text, good, 'tenant_mismatch'),
    ('a token hash that is not hex',    'staff',    current_setting('t010.st1'),     '',                              ta, 'NOT-HEX', 'session_token_invalid')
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
select pg_temp.s010_true(not exists (select 1 from app_session where token_hash = encode(digest('refuse-' || :'slug', 'sha256'), 'hex')),
  '[SC3] none of the refusals created a session');

-- ===========================================================================
-- session_validate / session_revoke (no actor: this is the middleware, before anyone is established)
-- ===========================================================================
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false), set_config('app.account_id', '', false);
-- Two sessions to age by hand.
insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at, issued_at, last_seen_at)
values (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_sess_exp',  now() - interval '1 minute', now() - interval '9 hours', now()),
       (:'ta'::uuid, 'staff', :'st1'::uuid, :'h_sess_idle', now() + interval '1 hour',   now() - interval '2 hours', now() - interval '31 minutes');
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

set role portico_app;
select session_revoke(:'ta'::uuid, :'h_staff') as r1 \gset
select session_revoke(:'ta'::uuid, :'h_staff') as r2 \gset
select count(*) as n from session_validate(:'ta'::uuid, :'h_staff') \gset v10_
select session_revoke(:'ta'::uuid, :'h_staffb') as r3 \gset
reset role;
select pg_temp.s010_true(:'r1' = 't' and :'r2' = 'f' and :'v10_n' = '0',
  '[SR1] session_revoke revokes once, is idempotent, and the revoked cookie validates to nothing');
select pg_temp.s010_true(:'r3' = 'f' and (select revoked_at is null from app_session where token_hash = :'h_staffb'),
  '[SR2] session_revoke cannot revoke another tenant''s session');
do $t$ declare msg text; begin
  begin perform session_validate(gen_random_uuid(), 'x'); exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is distinct from 'tenant_mismatch' then raise exception 'FAIL [SR3] session_validate foreign tenant: %', coalesce(msg, '(accepted)'); end if;
  msg := null;
  begin perform session_revoke(gen_random_uuid(), 'x'); exception when sqlstate '42501' then msg := sqlerrm; end;
  if msg is distinct from 'tenant_mismatch' then raise exception 'FAIL [SR3] session_revoke foreign tenant: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [SR3] session_validate and session_revoke refuse a foreign tenant argument';
end $t$;

-- ===========================================================================
-- business sign-in lock and lockout
-- ===========================================================================
select pg_temp.s010_true(
  exists (select 1 from pg_proc where oid = 'begin_business_login(uuid,citext)'::regprocedure and 'lock_timeout=3s' = any (proconfig)),
  '[BL1] begin_business_login waits at most 3 s for the per-account lock');
set role portico_app;
begin;
select begin_business_login(:'ta'::uuid, 'Lock@S010.test');
select count(*) as held from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() \gset
commit;
select count(*) as after from pg_locks where locktype = 'advisory' and pid = pg_backend_pid() \gset
reset role;
select pg_temp.s010_true(:'held' = '1' and :'after' = '0',
  '[BL2] begin_business_login holds an advisory lock until the transaction ends');

-- 9 failures with failed_logins 9: the count side decides. Then the tenth lock.
update business_account set failed_logins = 9 where id = :'acc_lock'::uuid;
set role portico_app;
select record_login_attempt(:'ta'::uuid, 'business', 'lock@s010.test', false, null) from generate_series(1, 9);
select coalesce(record_business_login_failure(:'ta'::uuid, :'acc_lock'::uuid)::text, 'none') as f9 \gset
reset role;
select pg_temp.s010_true(:'f9' = 'none' and (select locked_until is null and failed_logins = 10 from business_account where id = :'acc_lock'::uuid),
  '[BL3] failed_logins 10 with only 9 window failures does not lock');
set role portico_app;
select record_login_attempt(:'ta'::uuid, 'business', 'lock@s010.test', false, null);
select record_business_login_failure(:'ta'::uuid, :'acc_lock'::uuid) as f10 \gset
reset role;
select pg_temp.s010_true((select locked_until > now() + interval '14 minutes' from business_account where id = :'acc_lock'::uuid)
  and :'f10'::timestamptz = (select locked_until from business_account where id = :'acc_lock'::uuid),
  '[BL4] the tenth window failure locks for 15 minutes and returns the persisted time');
set role portico_app;
select coalesce(record_business_login_failure(:'ta'::uuid, :'acc_b'::uuid)::text, 'none') as fb \gset
reset role;
select pg_temp.s010_true(:'fb' = 'none' and (select failed_logins = 0 and locked_until is null from business_account where id = :'acc_b'::uuid),
  '[BL5] another tenant''s account is untouched');
-- failed_logins 8 plus 10 window failures: the consecutive side decides (the 9th does not lock, the 10th does)
set role portico_app;
select record_login_attempt(:'ta'::uuid, 'business', 'nine@s010.test', false, null) from generate_series(1, 10);
select coalesce(record_business_login_failure(:'ta'::uuid, :'acc_nine'::uuid)::text, 'none') as n9 \gset
reset role;
select pg_temp.s010_true(:'n9' = 'none' and (select failed_logins = 9 and locked_until is null from business_account where id = :'acc_nine'::uuid),
  '[BL6] failed_logins 9 with 10 window failures does not lock');
set role portico_app;
select record_login_attempt(:'ta'::uuid, 'business', 'nine@s010.test', false, null);
select record_business_login_failure(:'ta'::uuid, :'acc_nine'::uuid);
reset role;
select pg_temp.s010_true((select locked_until > now() + interval '14 minutes' from business_account where id = :'acc_nine'::uuid),
  '[BL7] the next failure, making it 10 consecutive, locks');

-- ===========================================================================
-- token_issue / token_consume / register_business_account
-- ===========================================================================
-- Issuing a claim invitation is staff-only; the identity is the context's.
set role portico_app;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('an anonymous caller',          '',         '',                              current_setting('t010.biz_a'), 'not_authenticated'),
    ('a business actor',             'business', '',                              current_setting('t010.biz_a'), 'not_authenticated'),
    ('staff without a staff id',     'staff',    '',                              current_setting('t010.biz_a'), 'not_authenticated'),
    ('a business that is claimed',   'staff',    current_setting('t010.st1'),     current_setting('t010.biz_c'), 'claim_not_available'),
    ('another tenant''s business',   'staff',    current_setting('t010.st1'),     current_setting('t010.biz_b'), 'claim_not_available')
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
set role portico_app;
select count(*) as n, coalesce(max(email::text), '') as e from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok1', :'biz_a'::uuid, null) \gset ti2_
reset role;
select pg_temp.s010_true(:'ti2_n' = '1' and :'ti2_e' = 'owner-a@s010.test'
  and (select count(*) = 1 and bool_and(expires_at > now() + interval '23 hours') from claim_token where token_hash = :'h_tok1' and tenant_id = :'ta'::uuid and consumed_at is null),
  '[TI2] staff issued a 24 hour claim invitation for the business''s contact email, stored hashed');
set role portico_app;
select count(*) as n from token_issue(:'ta'::uuid, 'claim_invitation', :'h_tok2', :'biz_a'::uuid, null) \gset ti3_
reset role;
select pg_temp.s010_true(:'ti3_n' = '1'
  and (select consumed_at is not null from claim_token where token_hash = :'h_tok1')
  and (select consumed_at is null from claim_token where token_hash = :'h_tok2'),
  '[TI3] a new invitation retires the previous one for the same business');
do $t$ declare msg text; begin
  begin perform * from token_issue(current_setting('t010.ta')::uuid, 'claim_invitation', 'NOT-HEX', current_setting('t010.biz_a')::uuid, null);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_hash_invalid' then raise exception 'FAIL [TI4] bad hash: %', coalesce(msg, '(accepted)'); end if;
  msg := null;
  begin perform * from token_issue(current_setting('t010.ta')::uuid, 'password_reset', current_setting('t010.h_tok1'), null, null);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_purpose_invalid' then raise exception 'FAIL [TI4] bad purpose: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [TI4] token_issue refuses a malformed hash and an unknown purpose';
end $t$;

-- email_verification resend: anonymous, and silent about whether an account exists.
select set_config('app.actor_type', '', false), set_config('app.staff_id', '', false);
set role portico_app;
select count(*) as n from token_issue(:'ta'::uuid, 'email_verification', encode(digest('rv1-' || :'slug', 'sha256'), 'hex'), null, 'unv@s010.test') \gset ev1_
select count(*) as n from token_issue(:'ta'::uuid, 'email_verification', encode(digest('rv2-' || :'slug', 'sha256'), 'hex'), null, 'nobody@s010.test') \gset ev2_
select count(*) as n from token_issue(:'ta'::uuid, 'email_verification', encode(digest('rv3-' || :'slug', 'sha256'), 'hex'), null, 'sus@s010.test') \gset ev3_
reset role;
select pg_temp.s010_true(:'ev1_n' = '1' and :'ev2_n' = '0' and :'ev3_n' = '0',
  '[TI5] an email verification is issued only for a pending, unverified account, and returns nothing otherwise');

-- token_consume: claim invitation
set role portico_app;
select count(*) as n, coalesce(max(legal_name), '') as l, coalesce(bool_or(account_exists)::text, '') as ae
from token_consume(:'ta'::uuid, 'claim_invitation', :'h_tok2', false) \gset tc1_
reset role;
select pg_temp.s010_true(:'tc1_n' = '1' and :'tc1_l' = 'Claim Co A' and :'tc1_ae' = 'false'
  and (select consumed_at is null from claim_token where token_hash = :'h_tok2'),
  '[TC1] token_consume(consume = false) confirms the business without burning the token');
set role portico_app;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('an unknown token',               encode(digest('nope', 'sha256'), 'hex')),
    ('an expired token',               current_setting('t010.h_tok_exp')),
    ('another tenant''s token',        current_setting('t010.h_tok_b')),
    ('a token whose business is claimed', current_setting('t010.h_tok_c')),
    ('a retired token',                current_setting('t010.h_tok1'))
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

-- register_business_account: only through a valid token; creates a verified active account; does not burn the token
set role portico_app;
select register_business_account(:'ta'::uuid, :'h_tok2', '$argon2id$v=19$fake') as new_acc \gset
reset role;
select pg_temp.s010_true(
  exists (select 1 from business_account where id = :'new_acc'::uuid and tenant_id = :'ta'::uuid and email = 'owner-a@s010.test'
            and status = 'active' and email_verified_at is not null and password_hash like '$argon2id$%')
  and (select consumed_at is null from claim_token where token_hash = :'h_tok2'),
  '[RA1] register_business_account created a verified account for the invited email and left the token for claim_business');
set role portico_app;
do $t$
declare c record; msg text;
begin
  for c in select * from (values
    ('the same token again (account exists)', current_setting('t010.h_tok2'), '$argon2id$v=19$fake', 'account_exists'),
    ('a password hash that is not argon2id',  current_setting('t010.h_tok2'), 'plain',               'password_hash_invalid'),
    ('an expired token',                      current_setting('t010.h_tok_exp'), '$argon2id$v=19$fake', 'token_invalid'),
    ('another tenant''s token',               current_setting('t010.h_tok_b'),   '$argon2id$v=19$fake', 'token_invalid')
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

-- End to end: the new account claims the business through claim_business (008), as the business actor.
select set_config('app.actor_type', 'business', false), set_config('app.account_id', :'new_acc', false);
set role portico_app;
select count(*) as n from claim_business(:'ta'::uuid, :'h_tok2') \gset cl_
reset role;
select pg_temp.s010_true(:'cl_n' = '1'
  and (select account_id = :'new_acc'::uuid from business where id = :'biz_a'::uuid)
  and (select consumed_at is not null from claim_token where token_hash = :'h_tok2')
  and exists (select 1 from audit_event where tenant_id = :'ta'::uuid and action = 'claim.consumed' and actor_id = :'new_acc'::uuid),
  '[RA3] claim_business bound the new account, burned the token, and audited the account as the actor');

-- token_consume: email verification burns the token and verifies the account
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
set role portico_app;
select count(*) as n from token_consume(:'ta'::uuid, 'email_verification', :'h_ver', true) \gset ev_
reset role;
select pg_temp.s010_true(:'ev_n' = '1'
  and (select status = 'active' and email_verified_at is not null from business_account where id = :'acc_unv'::uuid)
  and (select consumed_at is not null from auth_token where token_hash = :'h_ver'),
  '[TC3] consuming an email verification token verifies and activates the account');
set role portico_app;
do $t$ declare msg text; begin
  begin perform * from token_consume(current_setting('t010.ta')::uuid, 'email_verification', current_setting('t010.h_ver'), true);
  exception when others then msg := sqlerrm; end;
  if msg is distinct from 'token_invalid' then raise exception 'FAIL [TC4] reuse: %', coalesce(msg, '(accepted)'); end if;
  raise notice 'pass  [TC4] an email verification token cannot be used twice';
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
      format('insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values (%L, ''staff'', %L, %L, now())', tb, current_setting('t010.stb'), repeat('c', 64)),
      format('insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values (%L, ''staff'', %L, %L, now())', ta, current_setting('t010.st2'), repeat('d', 64))),
    ('business_account',
      format('insert into business_account (tenant_id, email) values (%L, %L)', tb, 'w-b@' || slug || '.test'),
      format('insert into business_account (tenant_id, email) values (%L, %L)', ta, 'w-a@' || slug || '.test')),
    ('claim_token',
      format('insert into claim_token (tenant_id, business_id, token_hash, expires_at) values (%L, %L, %L, now())', tb, current_setting('t010.biz_b'), repeat('e', 64)),
      format('insert into claim_token (tenant_id, business_id, token_hash, expires_at) values (%L, %L, %L, now())', ta, current_setting('t010.biz_a'), repeat('f', 64))),
    ('auth_token',
      format('insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values (%L, ''staff_invitation'', ''x@y.test'', %L, now())', tb, repeat('1', 64)),
      format('insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values (%L, ''staff_invitation'', ''x@y.test'', %L, now())', ta, repeat('2', 64)))
  ) as v(tbl, other_tenant_sql, own_tenant_sql)
  loop
    msg := null;
    begin execute c.other_tenant_sql;
    exception when sqlstate '42501' then msg := sqlerrm; end;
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

-- Cleanup (privileged): tenants cascade to every fixture row.
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');

