-- Proves 006 restores pre-authentication auditing without reopening forgery.
\set ON_ERROR_STOP on

create or replace function assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

-- Fixture: own tenant, unique slug, so this runs on a migrations-only DB and on a seeded one.
-- Created and captured as the privileged role, BEFORE dropping to portico_app.
insert into tenant (slug, name) values ('a006-fixture','Auth audit 006 fixture');
select (select id::text from resolve_tenant('a006-fixture')) as tid \gset
select set_config('app.tenant_id', :'tid', false);
set role portico_app;
select set_config('app.actor_type','none',false);
select set_config('app.account_id','',false);

-- The whole point: this must work with NO authenticated actor. (record_auth_event is the sign-in role's since 010.)
set role portico_auth;
do $t$ begin
  perform record_auth_event(current_setting('app.tenant_id')::uuid,
    'auth.login_failed','nobody@x.example','203.0.113.9'::inet,
    jsonb_build_object('reason','unknown_account'));
  raise notice 'pass  [A1] failed login auditable before authentication';
exception when others then raise exception 'FAIL [A1] %', sqlerrm; end $t$;

set role portico_app;
-- Read back as STAFF: 005 correctly denies anonymous actors any sight of the
-- audit log, so asserting as 'none' would prove nothing either way.
select set_config('app.actor_type','staff',false);
select assert_eq(count(*),1,'[A1] the row landed as a system event')
from audit_event where action='auth.login_failed' and actor_type='system';

select assert_eq(count(*),0,'[A2] the raw email is NOT stored')
from audit_event where after::text like '%nobody@x.example%';
select assert_eq(count(*),1,'[A2] a hash is stored instead')
from audit_event where after ? 'email_hash';
select set_config('app.actor_type','none',false);

-- The closed list holds.
set role portico_auth;
do $t$ begin
  perform record_auth_event(current_setting('app.tenant_id')::uuid,
    'submission.accepted', null, null, null);
  raise exception 'FAIL [A3] an arbitrary action was accepted';
exception when sqlstate '42501' then raise notice 'pass  [A3] non-auth action refused';
end $t$;

do $t$ begin
  perform record_auth_event(gen_random_uuid(),'auth.login_failed',null,null,null);
  raise exception 'FAIL [A4] a foreign tenant was accepted';
exception when sqlstate '42501' then raise notice 'pass  [A4] foreign tenant refused';
end $t$;

set role portico_app;
-- 005's forgery rule must still hold for everyone else.
select set_config('app.actor_type','business',false);
do $t$ begin
  insert into audit_event (tenant_id,actor_type,action,entity_type)
  values (current_setting('app.tenant_id')::uuid,'system','auth.login_succeeded','auth');
  raise exception 'FAIL [A5] 006 reopened direct forgery';
exception when insufficient_privilege then raise notice 'pass  [A5] direct forgery still blocked';
end $t$;
reset role;
