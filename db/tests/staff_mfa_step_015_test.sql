-- Proves 015: a TOTP step is spent through ONE security-definer function, as portico_auth, which holds no table privilege.
--   * consume_staff_mfa_step(tenant, staff, step) accepts a step only if it is above the stored one, and stores it;
--   * a step at or below the stored one, an unknown staff id, and another tenant's staff id are refused and write nothing;
--   * a tenant that is not the session's is refused (42501), a null or non-positive step is a caller bug (22023);
--   * portico_auth cannot read or write staff_user directly, portico_app and PUBLIC cannot execute the function;
--   * the function is owned by portico_definer, has the pinned search_path and the 3 s lock_timeout, and the definer's
--     column grant is exactly mfa_last_used_step (not the table, not a neighbouring column).
--
-- NO CLEANUP. This suite relies on its own per-suite database: setup.sh (and CI) create a fresh database for every suite and
-- drop it afterwards, so the tenants, staff rows and the s015_ helper this file creates go with that database. Run it
-- only in a database made for it. It IS safe to run twice in the same database (rollback_015_check.sh does): the tenant slug is
-- random per run and every fixture email carries it, so a second run finds only its own rows.
\set ON_ERROR_STOP on

create or replace function s015_assert_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

-- Fixture (superuser): two tenants, two staff in the first, one in the second.
select 's015-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'S015 A'), (:'slug' || '-b', 'S015 B');
insert into staff_user (tenant_id, email, password_hash, display_name, role)
select t.id, u.email, 'HASH', 'S', 'staff_viewer'
from tenant t join (values (:'slug' || '-one@s015.test'), (:'slug' || '-two@s015.test')) as u(email) on t.slug = :'slug' || '-a';
insert into staff_user (tenant_id, email, password_hash, display_name, role)
select id, :'slug' || '-victim@s015.test', 'HASH', 'S', 'staff_viewer' from tenant where slug = :'slug' || '-b';

select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb,
       (select id::text from staff_user where email = :'slug' || '-one@s015.test')    as one_id,
       (select id::text from staff_user where email = :'slug' || '-two@s015.test')    as two_id,
       (select id::text from staff_user where email = :'slug' || '-victim@s015.test') as victim_id
\gset

-- psql variables are not interpolated inside DO blocks; hand the ids over as settings.
select set_config('t015.ta', :'ta', false), set_config('t015.one_id', :'one_id', false);

-- Sign-in time: portico_auth, in tenant A, with no authenticated actor.
select set_config('app.tenant_id', :'ta', false);
set role portico_auth;
select set_config('app.actor_type', 'none', false);
select set_config('app.account_id', '', false);

-- [M1] The first step is accepted.
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, :'one_id'::uuid, 5000) is true, '[M1] the first step is accepted');
-- [M2] The SAME step is refused (<=, not <).
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, :'one_id'::uuid, 5000) is false, '[M2] the same step is refused');
-- [M3] A LOWER step is refused.
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, :'one_id'::uuid, 4999) is false, '[M3] a lower step is refused');
reset role;
select s015_assert_true((select mfa_last_used_step from staff_user where id = :'one_id'::uuid) = 5000,
                        '[M3b] a refused step does not move the stored step');
set role portico_auth;
-- [M4] A HIGHER step is accepted and moves the stored step forward.
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, :'one_id'::uuid, 5001) is true, '[M4] a higher step is accepted');
reset role;
select s015_assert_true((select mfa_last_used_step from staff_user where id = :'one_id'::uuid) = 5001,
                        '[M4b] the stored step moved forward');
set role portico_auth;

-- [M5] One account's step does not spend another's.
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, :'two_id'::uuid, 5000) is true, '[M5] another account of the tenant is unaffected');

-- [M6] Another tenant's staff id is refused with the session's own tenant, and nothing is written to it.
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, :'victim_id'::uuid, 9000) is false, '[M6] another tenant''s staff id is refused');
reset role;
select s015_assert_true((select mfa_last_used_step is null from staff_user where id = :'victim_id'::uuid),
                        '[M6b] the other tenant''s staff row is untouched');
set role portico_auth;

-- [M7] An unknown staff id is refused.
select s015_assert_true(consume_staff_mfa_step(:'ta'::uuid, gen_random_uuid(), 9000) is false, '[M7] an unknown staff id is refused');

-- [M8] A tenant that is not the session's is refused with 42501.
do $t$ begin
  perform consume_staff_mfa_step(gen_random_uuid(), current_setting('t015.one_id')::uuid, 9000);
  raise exception 'FAIL [M8] a foreign tenant was accepted';
exception when sqlstate '42501' then raise notice 'pass  [M8] a tenant that is not the session''s is refused (42501)';
end $t$;

-- [M9] A null or non-positive step is a caller bug, not a replay.
do $t$ begin
  perform consume_staff_mfa_step(current_setting('t015.ta')::uuid, current_setting('t015.one_id')::uuid, null);
  raise exception 'FAIL [M9a] a null step was accepted or refused quietly';
exception when sqlstate '22023' then raise notice 'pass  [M9a] a null step raises 22023';
end $t$;
do $t$ begin
  perform consume_staff_mfa_step(current_setting('t015.ta')::uuid, current_setting('t015.one_id')::uuid, 0);
  raise exception 'FAIL [M9b] a zero step was accepted or refused quietly';
exception when sqlstate '22023' then raise notice 'pass  [M9b] a non-positive step raises 22023';
end $t$;

-- [M10] portico_auth holds no table privilege on staff_user: not even on the column the function writes.
do $t$ begin
  perform 1 from staff_user limit 1;
  raise exception 'FAIL [M10a] portico_auth read staff_user';
exception when sqlstate '42501' then raise notice 'pass  [M10a] portico_auth cannot read staff_user';
end $t$;
do $t$ begin
  update staff_user set mfa_last_used_step = 1 where id = current_setting('t015.one_id')::uuid;
  raise exception 'FAIL [M10b] portico_auth updated staff_user.mfa_last_used_step directly';
exception when sqlstate '42501' then raise notice 'pass  [M10b] portico_auth cannot update mfa_last_used_step directly (42501)';
end $t$;
reset role;

-- [M11] Only portico_auth may execute it: not portico_app, not PUBLIC.
select s015_assert_true(has_function_privilege('portico_auth', 'consume_staff_mfa_step(uuid,uuid,bigint)', 'execute')
                        and not has_function_privilege('portico_app', 'consume_staff_mfa_step(uuid,uuid,bigint)', 'execute')
                        and not has_function_privilege('public', 'consume_staff_mfa_step(uuid,uuid,bigint)', 'execute'),
                        '[M11] only portico_auth may execute it');
set role portico_app;
do $t$ begin
  perform consume_staff_mfa_step(current_setting('t015.ta')::uuid, current_setting('t015.one_id')::uuid, 9000);
  raise exception 'FAIL [M11b] portico_app executed it';
exception when sqlstate '42501' then raise notice 'pass  [M11b] portico_app executing it is refused (42501)';
end $t$;
reset role;

-- [M12] Shape: security definer, owned by portico_definer, the pinned search_path AND the 3 s lock_timeout (proconfig is replaced
-- wholesale by CREATE OR REPLACE, so each setting is asserted on its own).
select s015_assert_true((select p.prosecdef and pg_get_userbyid(p.proowner) = 'portico_definer'
                         from pg_proc p where p.oid = 'consume_staff_mfa_step(uuid,uuid,bigint)'::regprocedure),
                        '[M12a] security definer, owned by portico_definer');
select s015_assert_true((select 'search_path=pg_catalog, public, pg_temp' = any (p.proconfig)
                         from pg_proc p where p.oid = 'consume_staff_mfa_step(uuid,uuid,bigint)'::regprocedure),
                        '[M12b] search_path is pg_catalog, public, pg_temp');
select s015_assert_true((select 'lock_timeout=3s' = any (p.proconfig)
                         from pg_proc p where p.oid = 'consume_staff_mfa_step(uuid,uuid,bigint)'::regprocedure),
                        '[M12c] lock_timeout is 3s');

-- [M13] The definer's grant is the ONE column, and nothing wider.
select s015_assert_true(has_column_privilege('portico_definer', 'staff_user', 'mfa_last_used_step', 'update')
                        and not has_column_privilege('portico_definer', 'staff_user', 'role', 'update')
                        and not has_column_privilege('portico_definer', 'staff_user', 'password_hash', 'update')
                        and not has_column_privilege('portico_definer', 'staff_user', 'mfa_secret', 'update')
                        and not has_table_privilege('portico_definer', 'staff_user', 'update')
                        and not has_table_privilege('portico_definer', 'staff_user', 'delete'),
                        '[M13] the definer may update mfa_last_used_step and no other staff_user column');
select s015_assert_true(not has_column_privilege('portico_auth', 'staff_user', 'mfa_last_used_step', 'update')
                        and not has_column_privilege('portico_app', 'staff_user', 'mfa_last_used_step', 'update'),
                        '[M13b] neither login role may update the column');

-- [M14] The pin: 990 lists it for portico_auth and for nobody else.
select s015_assert_true(exists (select 1 from role_execute_pin where role_name = 'portico_auth' and signature = 'consume_staff_mfa_step(uuid,uuid,bigint)')
                        and not exists (select 1 from role_execute_pin where role_name <> 'portico_auth' and signature = 'consume_staff_mfa_step(uuid,uuid,bigint)'),
                        '[M14] 990 pins it for portico_auth only');
