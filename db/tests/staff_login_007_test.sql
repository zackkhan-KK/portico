-- Proves 007: a staff lockout can be persisted before authentication, the
-- function counts failures itself, and it cannot be aimed across tenants.
-- Self-seeding: creates its own tenants under a unique slug and removes them.
-- Its two helper functions are prefixed and dropped at the end, so it neither
-- relies on nor disturbs the helpers other suites define.
\set ON_ERROR_STOP on

create or replace function s007_assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function s007_assert_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

-- Fixture (superuser). Two tenants; four staff in the first, one in the second.
select 's007-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'S007 A'), (:'slug' || '-b', 'S007 B');
insert into staff_user (tenant_id, email, password_hash, display_name, role)
select t.id, u.email, 'HASH', 'S', 'staff_admin'
from tenant t
join (values ('lock@s007.test'), ('nine@s007.test'), ('noattempts@s007.test'), ('eight@s007.test')) as u(email)
  on t.slug = :'slug' || '-a';
insert into staff_user (tenant_id, email, password_hash, display_name, role)
select id, 'victim@s007.test', 'HASH', 'S', 'staff_admin' from tenant where slug = :'slug' || '-b';

select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb,
       (select id::text from staff_user where email = 'lock@s007.test')       as lock_id,
       (select id::text from staff_user where email = 'nine@s007.test')       as nine_id,
       (select id::text from staff_user where email = 'noattempts@s007.test') as none_id,
       (select id::text from staff_user where email = 'eight@s007.test')      as eight_id,
       (select id::text from staff_user where email = 'victim@s007.test')     as victim_id
\gset

-- psql variables are not interpolated inside DO blocks; hand the ids over as settings.
select set_config('t007.ta', :'ta', false),
       set_config('t007.lock_id', :'lock_id', false),
       set_config('t007.nine_id', :'nine_id', false),
       set_config('t007.eight_id', :'eight_id', false);

-- The application role, in tenant A, with NO authenticated actor: sign-in time.
select set_config('app.tenant_id', :'ta', false);
set role portico_auth;
select set_config('app.actor_type', 'none', false);
select set_config('app.account_id', '', false);

-- [L1] A tenant that is not the session's is refused.
do $t$ begin
  perform record_staff_login_failure(gen_random_uuid(), current_setting('t007.lock_id')::uuid);
  raise exception 'FAIL [L1] a foreign tenant was accepted';
exception when sqlstate '42501' then raise notice 'pass  [L1] foreign tenant refused';
end $t$;

-- [L2] Another tenant's staff id does nothing, even with the session's own tenant.
select s007_assert_true(record_staff_login_failure(:'ta'::uuid, :'victim_id'::uuid) is null,
                        '[L2] a staff id from another tenant returns null');
reset role;
select s007_assert_eq((select failed_logins from staff_user where id = :'victim_id'::uuid), 0,
                      '[L2] the other tenant''s staff row is untouched');
select s007_assert_true((select locked_until is null from staff_user where id = :'victim_id'::uuid),
                        '[L2] the other tenant''s staff row is not locked');
set role portico_auth;

-- [L3] Nine failures do not lock; the tenth does. Each failure is recorded the
-- way the application records it: login_attempt first, then the function.
do $t$ begin
  for i in 1..9 loop
    perform record_login_attempt(current_setting('t007.ta')::uuid, 'staff', 'nine@s007.test', false, null);
    perform record_staff_login_failure(current_setting('t007.ta')::uuid, current_setting('t007.nine_id')::uuid);
  end loop;
end $t$;
reset role;
select s007_assert_eq((select failed_logins from staff_user where id = :'nine_id'::uuid), 9,
                      '[L3] nine failures are counted');
select s007_assert_true((select locked_until is null from staff_user where id = :'nine_id'::uuid),
                        '[L3] nine failures do not lock');

set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'nine@s007.test', false, null);
select record_staff_login_failure(:'ta'::uuid, :'nine_id'::uuid) as nine_locked \gset
reset role;
select s007_assert_true((select locked_until > now() + interval '14 minutes' from staff_user where id = :'nine_id'::uuid),
                        '[L3] the tenth failure locks for 15 minutes');
select s007_assert_true(:'nine_locked'::timestamptz = (select locked_until from staff_user where id = :'nine_id'::uuid),
                        '[L3] the function returns the persisted locked_until');

-- [L4] The function counts login_attempt rows and nothing else. It takes no count
-- argument, and calling it many times with no attempts on record never locks.
select s007_assert_eq((select pronargs from pg_proc where proname = 'record_staff_login_failure'), 2,
                      '[L4] the signature carries no caller-supplied count');
set role portico_auth;
select record_staff_login_failure(:'ta'::uuid, :'none_id'::uuid) from generate_series(1, 25);
reset role;
select s007_assert_true((select locked_until is null and failed_logins = 25 from staff_user where id = :'none_id'::uuid),
                        '[L4] 25 calls with no login_attempt rows do not lock');

-- [L5] Rows that are not this account's recent staff failures do not count:
-- successes, another actor type, another email, and attempts outside the window.
-- failed_logins is 9, so the consecutive-failure condition is met by the call below
-- and ONLY the window count stands between this account and a lock. If any one of
-- the four filters in the function's count were removed, the 20 rows each group
-- adds would push the count past 10 and lock it.
update staff_user set failed_logins = 9 where id = :'lock_id'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'lock@s007.test', true, null) from generate_series(1, 20);
select record_login_attempt(:'ta'::uuid, 'staff', 'someone-else@s007.test', false, null) from generate_series(1, 20);
select record_login_attempt(:'ta'::uuid, 'business', 'lock@s007.test', false, null) from generate_series(1, 20);
reset role;
insert into login_attempt (tenant_id, actor_type, email, succeeded, attempted_at)
select :'ta'::uuid, 'staff', 'lock@s007.test', false, now() - interval '16 minutes'
from generate_series(1, 20);
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'lock@s007.test', false, null);
select coalesce(record_staff_login_failure(:'ta'::uuid, :'lock_id'::uuid)::text, 'none') as lock_result \gset
reset role;
select s007_assert_true(:'lock_result' = 'none'
                        and (select locked_until is null and failed_logins = 10 from staff_user where id = :'lock_id'::uuid),
                        '[L5] successes, other actors, other emails and stale rows do not lock');

-- [L6] The privilege is the app role's alone.
select s007_assert_true(has_function_privilege('portico_auth', 'record_staff_login_failure(uuid,uuid)', 'execute'),
                        '[L6] portico_auth may execute record_staff_login_failure');
select s007_assert_true(not has_function_privilege('public', 'record_staff_login_failure(uuid,uuid)', 'execute'),
                        '[L6] public may not execute record_staff_login_failure');
select s007_assert_true(has_function_privilege('portico_auth', 'begin_staff_login(uuid,citext)', 'execute'),
                        '[L6] portico_auth may execute begin_staff_login');
select s007_assert_true(not has_function_privilege('public', 'begin_staff_login(uuid,citext)', 'execute'),
                        '[L6] public may not execute begin_staff_login');

-- [L7] Failures from before a successful sign-in do not lock the person who then
-- signed in: 10 failures in the window, but failed_logins was reset to 0 by the sign-in.
update staff_user set failed_logins = 0 where id = :'none_id'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'noattempts@s007.test', false, null) from generate_series(1, 10);
select record_staff_login_failure(:'ta'::uuid, :'none_id'::uuid);
reset role;
select s007_assert_true((select locked_until is null and failed_logins = 1 from staff_user where id = :'none_id'::uuid),
                        '[L7] 10 window failures after a sign-in reset do not lock');

-- [L8] The consecutive-failure threshold is exactly 10, from both sides. With
-- failed_logins = 8 and 10 failures in the window, the call that makes it 9 does
-- not lock, and the next call, which makes it 10, does.
update staff_user set failed_logins = 8 where id = :'eight_id'::uuid;
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'eight@s007.test', false, null) from generate_series(1, 10);
select record_staff_login_failure(:'ta'::uuid, :'eight_id'::uuid);
reset role;
select s007_assert_true((select locked_until is null and failed_logins = 9 from staff_user where id = :'eight_id'::uuid),
                        '[L8] failed_logins 9 with 10 window failures does not lock');
set role portico_auth;
select record_login_attempt(:'ta'::uuid, 'staff', 'eight@s007.test', false, null);
select record_staff_login_failure(:'ta'::uuid, :'eight_id'::uuid);
reset role;
select s007_assert_true((select locked_until > now() + interval '14 minutes' and failed_logins = 10
                         from staff_user where id = :'eight_id'::uuid),
                        '[L8] the next failure, making it 10 consecutive, locks');

-- [L9] begin_staff_login: refuses a foreign tenant, and takes the advisory lock
-- that serialises attempts on one account until the transaction ends.
set role portico_auth;
do $t$ begin
  perform begin_staff_login(gen_random_uuid(), 'lock@s007.test');
  raise exception 'FAIL [L9] a foreign tenant was accepted';
exception when sqlstate '42501' then raise notice 'pass  [L9] begin_staff_login refuses a foreign tenant';
end $t$;
begin;
select begin_staff_login(:'ta'::uuid, 'lock@s007.test');
select s007_assert_eq((select count(*) from pg_locks where locktype = 'advisory' and pid = pg_backend_pid()), 1,
                      '[L9] begin_staff_login holds an advisory lock for the transaction');
commit;
select s007_assert_eq((select count(*) from pg_locks where locktype = 'advisory' and pid = pg_backend_pid()), 0,
                      '[L9] the lock is released when the transaction ends');
reset role;

-- Cleanup (superuser): tenants cascade to staff_user and login_attempt.
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');
drop function s007_assert_true(boolean, text);
drop function s007_assert_eq(bigint, bigint, text);
