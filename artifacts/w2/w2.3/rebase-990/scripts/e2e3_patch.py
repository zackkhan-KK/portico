root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/'

# ---- sessions_010 [E2]/[E3]: the literal lists the pin is compared against ----
p = root + 'db/tests/sessions_010_test.sql'
s = open(p).read()
def rep(old, new):
    global s
    assert old in s, old[:80]
    s = s.replace(old, new, 1)
rep("""  (select count(*) = 9 and bool_and(signature = any (array[
      'get_active_form(uuid,text)', 'issue_upload_intent(uuid,text,bigint,text)', 'list_active_forms(uuid)',
      'public_submit(uuid,text,jsonb,jsonb,text[],text,inet)', 'record_app_auth_event(uuid,text,citext,inet,jsonb)',
      'resolve_tenant(text)', 'session_revoke(uuid,text)', 'session_revoke_all(uuid,text)', 'session_validate(uuid,text)']))""",
    """  (select count(*) = 10 and bool_and(signature = any (array[
      'delete_own_unconsumed_upload_keys(uuid,text[])', 'get_active_form(uuid,text)', 'issue_upload_intent(uuid,text,bigint,text,text,text)', 'list_active_forms(uuid)',
      'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)', 'record_app_auth_event(uuid,text,citext,inet,jsonb)',
      'resolve_tenant(text)', 'session_revoke(uuid,text)', 'session_revoke_all(uuid,text)', 'session_validate(uuid,text)']))""")
rep("'[E2] portico_app may execute exactly its pinned definer functions (nine)');", "'[E2] portico_app may execute exactly its pinned definer functions (ten)');")
rep("""select pg_temp.s010_true(
  not exists (select 1 from role_execute_pin where role_name = 'portico_app' and signature in""", """select pg_temp.s010_true(
  (select count(*) = 6 and bool_and(signature = any (array[
      'delete_unconsumed_upload_keys(uuid,text[],interval)', 'known_storage_keys(uuid,text[])', 'list_pending_documents(uuid)',
      'list_tenant_ids()', 'list_unconsumed_upload_keys(uuid,interval)', 'set_document_scan_status(uuid,text,text)']))
   from role_execute_pin where role_name = 'portico_scanner')
  and (select array_agg(p.oid::regprocedure::text order by p.oid::regprocedure::text)
       from pg_proc p join pg_namespace n on n.oid = p.pronamespace
       where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_scanner', p.oid, 'execute'))
      = (select array_agg(signature order by signature) from role_execute_pin where role_name = 'portico_scanner'),
  '[E3b] portico_scanner may execute exactly its pinned definer functions (six): the scan and sweep set, and nothing of the request path or of sign-in');
select pg_temp.s010_true(
  not exists (select 1 from role_execute_pin where role_name in ('portico_app', 'portico_auth') and signature in
                ('set_document_scan_status(uuid,text,text)', 'list_pending_documents(uuid)', 'list_tenant_ids()', 'list_unconsumed_upload_keys(uuid,interval)',
                 'delete_unconsumed_upload_keys(uuid,text[],interval)', 'known_storage_keys(uuid,text[])'))
  and not exists (select 1 from role_execute_pin where role_name = 'portico_scanner' and signature in
                ('session_create(uuid,text,inet,text,text)', 'token_issue(uuid,text,text,uuid,citext)', 'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)',
                 'issue_upload_intent(uuid,text,bigint,text,text,text)', 'session_validate(uuid,text)')),
  '[E3c] the three exclusive sets do not overlap where they must not: the verdict and the sweep are the scanner''s alone; the scanner mints no session and takes no submission');
select pg_temp.s010_true(
  not exists (select 1 from role_execute_pin where role_name = 'portico_app' and signature in""")
open(p, 'w').write(s)

# ---- definer_008: S1 list, with the two functions 011 adds after list_pending ----
p = root + 'db/tests/definer_008_test.sql'
s = open(p).read()
rep("    'known_storage_keys(uuid,text[])',\n", "    'known_storage_keys(uuid,text[])',\n    'list_pending_documents(uuid)',\n    'delete_own_unconsumed_upload_keys(uuid,text[])',\n")
s = s.replace('EXACTLY these thirty (thirteen from 008, eleven from 010, six from 011)', 'EXACTLY these thirty-one (thirteen from 008, eleven from 010, seven from 011)')
s = s.replace('exactly the thirty expected (thirteen from 008, eleven from 010, six from 011)', 'exactly the thirty-one expected (thirteen from 008, eleven from 010, seven from 011)')
open(p, 'w').write(s)
print('ok')
