-- Proves the four defects 002 shipped with are closed.
\set ON_ERROR_STOP on
\pset tuples_only on

create or replace function assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $$;

insert into tenant (slug, name) values ('lf','Lake Forest'), ('oc','Other City');
insert into staff_user (tenant_id, email, password_hash, display_name, role)
select id,'staff@lf.test','SECRET_HASH','S','staff_admin' from tenant where slug='lf';
insert into business_account (tenant_id, email, status)
select id,'a@lf.test','active' from tenant where slug='lf';
insert into business_account (tenant_id, email, status)
select id,'b@lf.test','active' from tenant where slug='lf';
insert into business (tenant_id, account_id, legal_name, source)
select t.id,a.id,'Alpha','portal' from tenant t join business_account a on a.tenant_id=t.id and a.email='a@lf.test' where t.slug='lf';
insert into business (tenant_id, account_id, legal_name, source)
select t.id,a.id,'Beta','portal' from tenant t join business_account a on a.tenant_id=t.id and a.email='b@lf.test' where t.slug='lf';
insert into form_definition (tenant_id,key,version,title,schema,is_active)
select id,'commercial_registration',1,'Reg','{"fields":[]}'::jsonb,true from tenant where slug='lf';
insert into submission (tenant_id,business_id,form_definition_id,form_version,data)
select b.tenant_id,b.id,f.id,1,'{}'::jsonb from business b join form_definition f on f.tenant_id=b.tenant_id where b.legal_name='Beta';
insert into submission_note (tenant_id,submission_id,author_id,body,visibility)
select s.tenant_id,s.id,u.id,'INTERNAL ONLY','internal' from submission s join staff_user u on u.tenant_id=s.tenant_id;

-- Session context is established BEFORE dropping to portico_app: in the real
-- application these values come from the verified session, not from a query
-- the app role would itself be unable to run under RLS.
select set_config('app.tenant_id',(select id::text from resolve_tenant('lf')),false);
select set_config('app.actor_type','business',false);
select set_config('app.account_id',(select id::text from business_account where email='a@lf.test'),false);

set role portico_app;

-- DEFECT 1: business reading staff-only tables
select assert_eq(count(*),0,'[D1] business cannot read staff_user password hashes') from staff_user;
select assert_eq(count(*),1,'[D1] business sees only its own account row')          from business_account;
select assert_eq(count(*),0,'[D1] business cannot read claim_token')                from claim_token;
select assert_eq(count(*),0,'[D1] business cannot read export_job')                 from export_job;
select assert_eq(count(*),0,'[D1] business cannot read contact_segment')            from contact_segment;
select assert_eq(count(*),0,'[D1] business cannot read other internal notes')       from submission_note;
select assert_eq(count(*),0,'[D1] business cannot read the tenant row')             from tenant;
select assert_eq(count(*),1,'[D1] business CAN read the active public form')        from form_definition;

-- DEFECT 2: audit trail must be append-only
-- 005 requires a business audit row to declare its own account, so a
-- business cannot forge one for staff or for another account.
insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type)
values (current_setting('app.tenant_id')::uuid,'business',
        current_setting('app.account_id')::uuid,'test.event','test');
do $$ begin
  begin
    update audit_event set action='tampered';
    raise exception 'FAIL [D2] audit_event was UPDATEable';
  exception when insufficient_privilege then raise notice 'pass  [D2] audit UPDATE denied';
  end;
  begin
    delete from audit_event;
    raise exception 'FAIL [D2] audit_event was DELETEable';
  exception when insufficient_privilege then raise notice 'pass  [D2] audit DELETE denied';
  end;
end $$;
select assert_eq(count(*),0,'[D2] business cannot READ the audit log') from audit_event;

-- DEFECT 3: anonymous submission must work
select set_config('app.actor_type','none',false);
select set_config('app.account_id','',false);
do $$
declare v_t uuid; v_r record; v_k text;
begin
  select id into v_t from resolve_tenant('lf');
  if (select count(*) from get_active_form(v_t,'commercial_registration')) <> 1 then
    raise exception 'FAIL [D3] anonymous cannot read the active form';
  end if;
  raise notice 'pass  [D3] anonymous reads the active form';

  select storage_key into v_k from issue_upload_intent(v_t,'application/pdf',500000,'hash');
  raise notice 'pass  [D3] anonymous obtains an upload key';

  select * into v_r from public_submit(v_t,'commercial_registration','{"x":1}'::jsonb,
    '{"legal_name":"Gamma LLC","contact_email":"g@x.example"}'::jsonb,
    array[v_k],'idem-1',null);
  if v_r.reference is null then raise exception 'FAIL [D3] no reference returned'; end if;
  raise notice 'pass  [D3] anonymous submission succeeds, reference %', v_r.reference;

  -- idempotency
  if (select s.reference from public_submit(v_t,'commercial_registration','{"x":1}'::jsonb,
      '{"legal_name":"Gamma LLC","contact_email":"g@x.example"}'::jsonb,
      array[]::text[],'idem-1',null) s) <> v_r.reference then
    raise exception 'FAIL [D3] double submit created a second registration';
  end if;
  raise notice 'pass  [D3] double submit is idempotent';

  -- a consumed key cannot be replayed
  begin
    perform public_submit(v_t,'commercial_registration','{}'::jsonb,
      '{"legal_name":"Replay","contact_email":"r@x.example"}'::jsonb,
      array[v_k],'idem-2',null);
    raise exception 'FAIL [D3] a consumed upload key was reused';
  exception when sqlstate '22023' then raise notice 'pass  [D3] consumed upload key rejected';
  end;

end $$;

-- DEFECT 4: the document was attached through the intent. Verified as STAFF:
-- an anonymous actor correctly cannot read documents, so checking as 'none'
-- would prove nothing.
select set_config('app.actor_type','staff',false);
select assert_eq(count(*),1,'[D4] pre-submission upload bound to its submission')
from submission_document;
select assert_eq(count(*),1,'[D4] upload intent marked consumed')
from upload_intent where consumed_at is not null;
select assert_eq(count(*),1,'[D4] submission.created audit row written')
from audit_event where action = 'submission.created';
select set_config('app.actor_type','none',false);

-- A stranger must not attach a submission to an already-claimed business
do $$
declare v_t uuid; v_r record;
begin
  select id into v_t from resolve_tenant('lf');
  select * into v_r from public_submit(v_t,'commercial_registration','{}'::jsonb,
    '{"legal_name":"Alpha","contact_email":"a@lf.test"}'::jsonb,
    array[]::text[],'idem-3',null);
  if v_r.business_id = (select id from business where legal_name='Alpha' and account_id is not null limit 1) then
    raise exception 'FAIL [D3] stranger attached to a CLAIMED business';
  end if;
  raise notice 'pass  [D3] stranger cannot attach to a claimed business';
end $$;

reset role;
