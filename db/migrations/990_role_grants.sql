-- Portico 990: the ONLY place the per-role EXECUTE lists are pinned and applied. Runs last (lexical order), on every
-- migrate, and is idempotent. See docs/reviews/role-grants-contract.md.
--
-- WHY A FILE OF ITS OWN. 010 used to pin the lists itself and raise if a named function did not exist. A later migration
-- that replaces a signature (or adds a function) would make a SECOND apply of the chain abort in 010, and the startup
-- guard would refuse to boot. Pinning in the newest file fixes that: it always sees the final schema. Every migration
-- still does `revoke ... from public` on the functions it creates, so the gap between that migration and this file is
-- default-deny.
--
-- WHAT IT DOES, each time it runs
--   1. Raises if a listed signature does not exist (it is the newest file and must match the schema), and if a
--      security-definer function in public is listed for NO role and not on the explicit "executable by nobody" list:
--      a new function must be placed here deliberately.
--   2. Revokes EXECUTE on every security-definer function in public from PUBLIC, portico_app, portico_auth and
--      portico_scanner (all four roles must exist: 011 creates portico_scanner, and 990 raises without it).
--   3. Grants exactly the pinned signatures to each role.
--   4. Records the pin in role_execute_pin, the single list that DbRoleGuard reads at startup and that sessions_010
--      [E2]/[E3] compare against. portico_app can read it; nothing but a superuser can write it.
--
-- WHO MAY EXECUTE WHAT
--   portico_app   the request path: public forms, the tenant bootstrap, session_validate (the middleware), logout, and the one
--                 cleanup it may run, delete_own_unconsumed_upload_keys (only intents the calling transaction inserted, at most 20), and record_upload_refusal (the audit row of a refused upload).
--   portico_scanner  the scan, sweep and EXPORT WORKER (ConnectionStrings:Scanner), which never serves a request, and exactly EIGHTEEN functions:
--                 the seven of 011: set_document_scan_status (which also checks session_user), list_pending_documents, list_tenant_ids, list_tenants_with_pending,
--                 list_unconsumed_upload_keys, delete_unconsumed_upload_keys (the sweep's delete) and known_storage_keys; the seven of 013, the export worker:
--                 export_tenants_with_work, export_claim, export_renew_lease, export_businesses_page, export_submissions_page, export_complete, export_fail; and the four of
--                 013's retention sweep: export_purge_candidates, export_purge_mark, export_part_purgeable, export_purge_tenants. The request path cannot record a verdict, list the queue, run the
--                 sweep, claim, read or complete an export job, or ask which export files may be deleted.
--   portico_auth  sign-in and claim: the ONLY role that can execute session_create and token_issue, and the lockout,
--                 account-creating and enumeration-capable functions (see 010's header for why).
--   nobody        resolve_session (005, retired) and the email-change trigger function.
--
-- ADDING OR REPLACING A SECURITY-DEFINER FUNCTION: edit the lists below in the same commit as the migration that does it.
-- ROLLBACK: db/rollback/990_down.sql drops role_execute_pin and nothing else; roll the migration that changed the lists
-- back, restore the previous version of this file, and re-run it. The chain, newest first: 013_down, 012_down, 990_down, 011_down, 010_down, 008_down
-- (db/tests/rollback_011_check.sh does the 011 step and compares the pin before and after; rollback_012_check.sh the 012 step, rollback_013_check.sh the 013 step).

begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '990 must run as a superuser (current role: %)', current_user;
  end if;
  if (select count(*) from pg_roles where rolname in ('portico_definer', 'portico_app', 'portico_auth', 'portico_scanner')) <> 4 then
    raise exception '990 needs portico_definer, portico_app, portico_auth and portico_scanner: apply 002, 008, 010 and 011 first';
  end if;
end $r$;

create table if not exists role_execute_pin (
  role_name text not null check (role_name in ('portico_app', 'portico_auth', 'portico_scanner')),
  signature text not null,
  primary key (role_name, signature)
);
revoke all on role_execute_pin from public;
revoke all on role_execute_pin from portico_app, portico_auth;
grant select on role_execute_pin to portico_app;
-- portico_auth holds NO table privilege of any kind, this one included (DbRoleGuard and sessions_010 [X2] pin that).
-- The startup guard reads both roles' pins over the portico_app connection.

do $r$
declare
  pins constant text[][] := array[
    -- role,           signature
    ['portico_app',  'export_download_open(uuid,uuid,integer)'],
    ['portico_app',  'export_request(uuid,text,text,integer)'],
    ['portico_app',  'get_active_form(uuid,text)'],
    ['portico_app',  'delete_own_unconsumed_upload_keys(uuid,text[])'],
    ['portico_app',  'record_upload_refusal(uuid,text,text)'],
    ['portico_app',  'issue_upload_intent(uuid,text,bigint,text,text,text)'],
    ['portico_app',  'list_active_forms(uuid)'],
    ['portico_app',  'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)'],
    ['portico_app',  'record_app_auth_event(uuid,text,citext,inet,jsonb)'],
    ['portico_app',  'resolve_tenant(text)'],
    ['portico_app',  'session_revoke(uuid,text)'],
    ['portico_app',  'session_revoke_all(uuid,text)'],
    ['portico_app',  'session_validate(uuid,text)'],

    ['portico_auth', 'begin_business_login(uuid,citext)'],
    ['portico_auth', 'begin_staff_login(uuid,citext)'],
    ['portico_auth', 'claim_business(uuid,text)'],
    ['portico_auth', 'record_auth_event(uuid,text,citext,inet,jsonb)'],
    ['portico_auth', 'record_business_login_failure(uuid,uuid)'],
    ['portico_auth', 'record_login_attempt(uuid,text,citext,boolean,inet)'],
    ['portico_auth', 'record_staff_login_failure(uuid,uuid)'],
    ['portico_auth', 'register_business_account(uuid,text,text)'],
    ['portico_auth', 'resolve_business_login(uuid,citext)'],
    ['portico_auth', 'resolve_staff_login(uuid,citext)'],
    ['portico_auth', 'session_create(uuid,text,inet,text,text)'],
    ['portico_auth', 'session_validate(uuid,text)'],
    ['portico_auth', 'token_consume(uuid,text,text,boolean)'],
    ['portico_auth', 'token_issue(uuid,text,text,uuid,citext)'],

    ['portico_scanner', 'delete_unconsumed_upload_keys(uuid,text[],interval)'],
    ['portico_scanner', 'export_businesses_page(uuid,uuid,integer,uuid,integer)'],
    ['portico_scanner', 'export_claim(uuid,integer)'],
    ['portico_scanner', 'export_complete(uuid,uuid,integer,text,bigint)'],
    ['portico_scanner', 'export_fail(uuid,uuid,integer,text)'],
    ['portico_scanner', 'export_part_purgeable(uuid,text[])'],
    ['portico_scanner', 'export_purge_candidates(uuid,integer,uuid)'],
    ['portico_scanner', 'export_purge_mark(uuid,uuid,boolean)'],
    ['portico_scanner', 'export_purge_tenants()'],
    ['portico_scanner', 'export_renew_lease(uuid,uuid,integer,integer)'],
    ['portico_scanner', 'export_submissions_page(uuid,uuid,integer,uuid,integer)'],
    ['portico_scanner', 'export_tenants_with_work()'],
    ['portico_scanner', 'known_storage_keys(uuid,text[])'],
    ['portico_scanner', 'list_pending_documents(uuid,timestamp with time zone,uuid)'],
    ['portico_scanner', 'list_tenant_ids()'],
    ['portico_scanner', 'list_tenants_with_pending()'],
    ['portico_scanner', 'list_unconsumed_upload_keys(uuid,interval)'],
    ['portico_scanner', 'set_document_scan_status(uuid,text,text)']
  ];
  -- Security-definer functions that NO login role may execute (listed so that "not pinned" is a decision, not an omission).
  nobody constant text[] := array['resolve_session(uuid,text)', 'invalidate_claim_tokens_on_email_change()'];
  i int; sig text; p record; r text;
  roles text[] := array['portico_app', 'portico_auth', 'portico_scanner'];
begin

  -- 1. Every listed signature must exist.
  for i in 1 .. array_length(pins, 1) loop
    if to_regprocedure(pins[i][2]) is null then
      raise exception '990: % is pinned for % but does not exist; edit the lists in 990 together with the migration that changed it', pins[i][2], pins[i][1];
    end if;
  end loop;
  foreach sig in array nobody loop
    if to_regprocedure(sig) is null then raise exception '990: % is on the executable-by-nobody list but does not exist', sig; end if;
  end loop;

  -- 1b. No security-definer function may be left out of the decision.
  for p in
    select pr.oid::regprocedure::text as sig
    from pg_proc pr join pg_namespace n on n.oid = pr.pronamespace
    where n.nspname = 'public' and pr.prosecdef
  loop
    if not exists (select 1 from generate_subscripts(pins, 1) g where pins[g][2] = p.sig) and p.sig <> all (nobody) then
      raise exception '990: security-definer function % is neither pinned to a role nor on the executable-by-nobody list', p.sig;
    end if;
  end loop;

  -- 2. Take everything away from everybody, then 3. grant exactly the pin.
  for p in
    select pr.oid::regprocedure as fn
    from pg_proc pr join pg_namespace n on n.oid = pr.pronamespace
    where n.nspname = 'public' and pr.prosecdef
  loop
    execute format('revoke all on function %s from public', p.fn);
    foreach r in array roles loop execute format('revoke all on function %s from %I', p.fn, r); end loop;
  end loop;
  for i in 1 .. array_length(pins, 1) loop
    execute format('grant execute on function %s to %I', pins[i][2], pins[i][1]);
  end loop;

  -- 4. The pin, as data.
  delete from role_execute_pin;
  for i in 1 .. array_length(pins, 1) loop
    insert into role_execute_pin (role_name, signature) values (pins[i][1], pins[i][2]);
  end loop;
end $r$;

commit;
