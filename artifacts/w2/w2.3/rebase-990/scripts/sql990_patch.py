p = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/db/migrations/011_submit_v2.sql'
s = open(p).read()

def rep(old, new, count=1):
    global s
    assert old in s, old[:90]
    s = s.replace(old, new, count)

# --- header: the new role and who executes what ---
rep('''-- Definer rules from 008: owned by portico_definer, search_path pinned IN the definition, EXECUTE to portico_app only
-- and revoked from public.''', '''--  8. portico_scanner (NEW; docs/reviews/role-grants-contract.md). A NOLOGIN role (setup.sh grants LOGIN from
--     PORTICO_SCANNER_PASSWORD) with no table, column or sequence privilege. It is the ONLY role that executes the scan and
--     sweep functions: set_document_scan_status, list_pending_documents, list_tenant_ids, list_unconsumed_upload_keys,
--     delete_unconsumed_upload_keys and known_storage_keys. Only the scan and sweep WORKER holds its connection
--     (ConnectionStrings:Scanner); the request path (portico_app) cannot record a verdict. set_document_scan_status also
--     checks that the SESSION user is a member of portico_scanner, which set_config cannot forge; the actor check stays as a
--     tripwire. The request path keeps exactly one new function: discard_own_upload_keys, which removes only intents
--     INSERTED BY THE CALLING TRANSACTION (a refused request cleaning up after itself).
--     WHO MAY EXECUTE WHAT is not decided here: db/migrations/990_role_grants.sql pins every list. This file only revokes
--     EXECUTE from PUBLIC on what it creates (default-deny until 990 runs).
--
-- Definer rules from 008: owned by portico_definer, search_path pinned IN the definition, EXECUTE revoked from public
-- and granted by 990.''')

# --- the role, before anything that names it ---
rep('''-- ---------------------------------------------------------------------------
-- Columns and constraints
-- ---------------------------------------------------------------------------
alter table submission    add column if not exists payload_hash text;''', '''-- ---------------------------------------------------------------------------
-- portico_scanner: login-only, no table privilege of any kind, member of nothing. Same shape as portico_auth (010).
-- ---------------------------------------------------------------------------
do $r$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_scanner') then
    begin
      create role portico_scanner nologin nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
    exception when duplicate_object then
      null;   -- another database migrating at the same moment created it: the normalising block below handles it
    end;
  end if;
end $r$;
do $r$
begin
  if exists (select 1 from pg_roles where rolname = 'portico_scanner'
             and (rolsuper or rolbypassrls or rolcreaterole or rolcreatedb or rolreplication)) then
    alter role portico_scanner nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
  end if;
end $r$;
do $r$
declare m record;
begin
  for m in select r.rolname from pg_auth_members am join pg_roles r on r.oid = am.roleid where am.member = 'portico_scanner'::regrole loop
    execute format('revoke %I from portico_scanner', m.rolname);
  end loop;
end $r$;
grant usage on schema public to portico_scanner;
revoke all on all tables    in schema public from portico_scanner;
revoke all on all sequences in schema public from portico_scanner;

-- ---------------------------------------------------------------------------
-- Columns and constraints
-- ---------------------------------------------------------------------------
alter table submission    add column if not exists payload_hash text;''')

# --- the grant lines of the two replaced functions leave 011 (990 grants) ---
rep('''revoke all on function issue_upload_intent(uuid, text, bigint, text, text, text) from public;
grant execute on function issue_upload_intent(uuid, text, bigint, text, text, text) to portico_app;''',
    '''revoke all on function issue_upload_intent(uuid, text, bigint, text, text, text) from public;''')
rep('''revoke all on function public_submit(uuid, text, jsonb, jsonb, text[], text, inet, integer, text) from public;
grant execute on function public_submit(uuid, text, jsonb, jsonb, text[], text, inet, integer, text) to portico_app;''',
    '''revoke all on function public_submit(uuid, text, jsonb, jsonb, text[], text, inet, integer, text) from public;''')

# --- set_document_scan_status: the session user is the wall ---
rep('''  if v_tenant is null then
    raise exception 'tenant_required' using errcode = '42501';
  end if;

  select d.id, d.scan_status into v_doc''', '''  -- The wall: the LOGIN role of this connection is portico_scanner (or a member). set_config cannot change session_user, so a request
  -- that has been talked into any actor cannot record a verdict. The actor check below stays as a tripwire.
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  if v_tenant is null then
    raise exception 'tenant_required' using errcode = '42501';
  end if;

  select d.id, d.scan_status into v_doc''')

# --- two new functions, before the owners block ---
rep('''-- ---------------------------------------------------------------------------
-- Owners and grants for the new functions: portico_definer owns, portico_app executes, PUBLIC does not.
-- ---------------------------------------------------------------------------''', '''-- The scan worker's queue: the documents of the session tenant still waiting for a verdict, oldest first, with what the worker needs to
-- find and read the file. Executable by portico_scanner only (990), and it checks that itself.
create or replace function list_pending_documents(p_tenant uuid)
returns table (id uuid, storage_key text, byte_size bigint)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  return query
    select d.id, d.storage_key, d.byte_size
    from submission_document d
    where d.tenant_id = p_tenant and d.scan_status = 'pending'
    order by d.uploaded_at, d.id
    limit 200;
end $fn$;

-- A refused request (a replay, a conflict, a stale form) removes the intents IT JUST ISSUED. Only rows inserted by the calling
-- transaction qualify (created_at = now(), and now() is the transaction's start), so it can never touch an older intent, a consumed one, or another request's.
-- This is the request path's own cleanup; the sweep's delete_unconsumed_upload_keys belongs to portico_scanner.
create or replace function discard_own_upload_keys(p_tenant uuid, p_keys text[])
returns table (storage_key text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  return query
    delete from upload_intent u
    where u.tenant_id = p_tenant
      and u.storage_key = any(p_keys)
      and u.consumed_at is null
      and u.created_at = now()                       -- now() is the TRANSACTION's start: only rows this transaction inserted
    returning u.storage_key;
end $fn$;

-- ---------------------------------------------------------------------------
-- Owners for the new functions: portico_definer owns, PUBLIC does not execute. WHO executes is pinned in 990.
-- ---------------------------------------------------------------------------''')
rep('''    'known_storage_keys(uuid, text[])'::regprocedure,
    'set_document_scan_status(uuid, text, text)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('revoke all on function %s from public', f);
    execute format('grant execute on function %s to portico_app', f);
  end loop;''', '''    'known_storage_keys(uuid, text[])'::regprocedure,
    'list_pending_documents(uuid)'::regprocedure,
    'discard_own_upload_keys(uuid, text[])'::regprocedure,
    'set_document_scan_status(uuid, text, text)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('revoke all on function %s from public', f);
  end loop;''')
open(p, 'w').write(s)
print('ok')
