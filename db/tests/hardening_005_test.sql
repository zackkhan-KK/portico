-- Proves the four holes 005 closes. Each was reproduced on a live database first.
\set ON_ERROR_STOP on

create or replace function assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $$;

-- Fixture: own tenant, unique slug, so this runs on a migrations-only DB and on a seeded one.
-- Created and captured as the privileged role, BEFORE dropping to portico_app.
insert into tenant (slug, name) values ('h005-fixture','Hardening 005 fixture');

insert into staff_user (tenant_id,email,password_hash,display_name,role)
select id,'adrian@lf.test','REAL_HASH','Adrian','staff_admin' from tenant where slug='h005-fixture';
insert into business_account (tenant_id,email,status,password_hash)
select id,'biz@lf.test','active','BIZ_HASH' from tenant where slug='h005-fixture';

select (select id::text from resolve_tenant('h005-fixture')) as tid,
       (select id::text from business_account where email='biz@lf.test'
               and tenant_id = (select id from tenant where slug='h005-fixture')) as acc
\gset

select set_config('app.tenant_id', :'tid', false);
set role portico_auth;

-- H1: login must work with no authenticated actor yet
select set_config('app.actor_type','none',false);
select assert_eq(count(*),1,'[H1] staff login resolves the account before auth')
from resolve_staff_login(:'tid'::uuid,'adrian@lf.test');
select assert_eq(count(*),1,'[H1] business login resolves before auth')
from resolve_business_login(:'tid'::uuid,'biz@lf.test');
-- (portico_auth, the role that serves sign-in since 010, has no table privilege at all; the unreadability
-- of staff_user for a login with no actor is shown for portico_app in staff_login_007 and definer_008.)
select assert_eq(case when has_table_privilege('portico_auth', 'staff_user', 'select') then 1 else 0 end, 0,
                 '[H1] staff_user itself is unreadable by the sign-in role');
select assert_eq((select count(*) from record_login_attempt(:'tid'::uuid,'staff','adrian@lf.test',false,null)),
                 1,'[H1] login attempts recordable before auth');

-- H2 and H3 are about what the request-path role can write
reset role;
set role portico_app;

-- H2: a business cannot forge an audit row
select set_config('app.actor_type','business',false);
select set_config('app.account_id', :'acc', false);
do $$ begin
  insert into audit_event (tenant_id,actor_type,action,entity_type)
  values (current_setting('app.tenant_id')::uuid,'staff','FORGED','submission');
  raise exception 'FAIL [H2] a business forged a STAFF audit row';
exception when insufficient_privilege then raise notice 'pass  [H2] forged staff audit row rejected';
end $$;
do $$ begin
  insert into audit_event (tenant_id,actor_type,actor_id,action,entity_type)
  values (current_setting('app.tenant_id')::uuid,'business',gen_random_uuid(),'IMPERSONATE','business');
  raise exception 'FAIL [H2] a business wrote an audit row as another account';
exception when insufficient_privilege then raise notice 'pass  [H2] audit row for another account rejected';
end $$;
do $$ begin
  insert into audit_event (tenant_id,actor_type,actor_id,action,entity_type)
  values (current_setting('app.tenant_id')::uuid,'business',
          current_setting('app.account_id')::uuid,'business.updated','business');
  raise notice 'pass  [H2] a business CAN write its own audit row';
exception when others then raise exception 'FAIL [H2] legitimate audit write blocked: %', sqlerrm;
end $$;

-- H3: a business cannot create a form
do $$ begin
  insert into form_definition (tenant_id,key,version,title,schema,is_active)
  values (current_setting('app.tenant_id')::uuid,'evil',1,'Evil','{}'::jsonb,true);
  raise exception 'FAIL [H3] a business created a form definition';
exception when insufficient_privilege then raise notice 'pass  [H3] business form creation rejected';
end $$;
do $$ begin
  insert into business_account (tenant_id,email,status)
  values (current_setting('app.tenant_id')::uuid,'rogue@x.example','active');
  raise exception 'FAIL [H3] a business created another account';
exception when insufficient_privilege then raise notice 'pass  [H3] business account creation rejected';
end $$;

-- H4: definer functions must refuse a tenant other than the session's
do $$ begin
  perform get_active_form(gen_random_uuid(),'commercial_registration');
  raise exception 'FAIL [H4] get_active_form accepted a foreign tenant';
exception when sqlstate '42501' then raise notice 'pass  [H4] get_active_form refuses a foreign tenant';
end $$;
do $$ begin
  perform public_submit(gen_random_uuid(),'commercial_registration','{}'::jsonb,
    '{"legal_name":"X"}'::jsonb,array[]::text[],'h4',null);
  raise exception 'FAIL [H4] public_submit accepted a foreign tenant';
exception when sqlstate '42501' then raise notice 'pass  [H4] public_submit refuses a foreign tenant';
end $$;
reset role;
set role portico_auth;
do $$ begin
  perform resolve_staff_login(gen_random_uuid(),'adrian@lf.test');
  raise exception 'FAIL [H4] resolve_staff_login accepted a foreign tenant';
exception when sqlstate '42501' then raise notice 'pass  [H4] resolve_staff_login refuses a foreign tenant';
end $$;

reset role;
