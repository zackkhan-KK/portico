import re
p = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/db/tests/submit_v2_011_test.sql'
s = open(p).read()

def rep(old, new, count=1):
    global s
    assert s.count(old) >= 1, old[:100]
    s = s.replace(old, new, count)

# ---- macros: who the session LOGGED IN as matters now, so the scanner is a SESSION AUTHORIZATION, not a SET ROLE ----
rep("""create or replace function s011_eq(""", """-- The scan and sweep functions check session_user (portico_scanner), which SET ROLE does not change. So acting as the scanner is
-- SET SESSION AUTHORIZATION, and every return to the privileged role resets it first.
\\set to_priv    'reset session authorization; reset role;'
\\set to_scanner 'reset session authorization; reset role; set session authorization portico_scanner;'
\\set to_app     'reset session authorization; reset role; set role portico_app;'

create or replace function s011_eq(""")

# ---- [A5]: who executes what is pinned in 990; the suite checks the PIN's consequences ----
a = s.index("select s011_true(\n  (select count(*) from expected e join pg_proc p")
b = s.index("'[A5] all seven functions are security definer, owned by portico_definer, search_path pinned, execute to portico_app only');") + len("'[A5] all seven functions are security definer, owned by portico_definer, search_path pinned, execute to portico_app only');")
a5 = """select s011_true(
  (select count(*) from expected e join pg_proc p on p.oid = to_regprocedure(e.sig)
    where p.prosecdef
      and pg_get_userbyid(p.proowner) = 'portico_definer'
      and p.proconfig @> array['search_path=pg_catalog, public, pg_temp']
      and not has_function_privilege('public', p.oid, 'execute')) = 9,
  '[A5] all nine functions are security definer, owned by portico_definer, search_path pinned, not executable by PUBLIC');
select s011_true(
  (select count(*) from pg_proc p where p.oid in (to_regprocedure('issue_upload_intent(uuid,text,bigint,text,text,text)'),
         to_regprocedure('public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)'), to_regprocedure('discard_own_upload_keys(uuid,text[])'))
     and has_function_privilege('portico_app', p.oid, 'execute') and not has_function_privilege('portico_scanner', p.oid, 'execute')) = 3,
  '[A6] the request path (portico_app) executes the three functions a request calls, and the scanner does not');
select s011_true(
  (select count(*) from pg_proc p where p.oid in (to_regprocedure('list_tenant_ids()'), to_regprocedure('list_unconsumed_upload_keys(uuid,interval)'),
         to_regprocedure('delete_unconsumed_upload_keys(uuid,text[],interval)'), to_regprocedure('known_storage_keys(uuid,text[])'),
         to_regprocedure('list_pending_documents(uuid)'), to_regprocedure('set_document_scan_status(uuid,text,text)'))
     and has_function_privilege('portico_scanner', p.oid, 'execute') and not has_function_privilege('portico_app', p.oid, 'execute')) = 6,
  '[A6] the scan and sweep functions are executable by portico_scanner ONLY: the request path cannot record a verdict or run the sweep');
select s011_true(
  (select not rolsuper and not rolbypassrls and not rolcreaterole and not rolcreatedb and not rolreplication from pg_roles where rolname = 'portico_scanner')
  and not exists (select 1 from pg_auth_members where member = 'portico_scanner'::regrole),
  '[A7] portico_scanner is unprivileged and a member of no role');
select s011_eq((select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace
                where n.nspname = 'public' and c.relkind in ('r','v','m','p','f')
                  and (has_table_privilege('portico_scanner', c.oid, 'select, insert, update, delete, truncate, references, trigger')
                       or has_any_column_privilege('portico_scanner', c.oid, 'select, insert, update, references'))), 0,
  '[A7] and it holds no table, view or column privilege of any kind: it reaches data only through the functions');""".replace("\n", "\n")
s = s[:a] + a5 + s[b:]
# the expected list in [A] gains the two new functions
rep(" ('known_storage_keys(uuid,text[])'),\n", " ('known_storage_keys(uuid,text[])'),\n ('list_pending_documents(uuid)'),\n ('discard_own_upload_keys(uuid,text[])'),\n")

# ---- section slicing helpers ----
def section(start_marker, end_marker):
    i = s.index(start_marker)
    j = s.index(end_marker, i + 1)
    return i, j

def transform(start_marker, end_marker, fn):
    global s
    i, j = section(start_marker, end_marker)
    s = s[:i] + fn(s[i:j]) + s[j:]

# ---- [E] the sweep: scanner functions, with the E9 app check kept as the app ----
def e(t):
    t = t.replace("\nreset role;\n", "\n:to_priv\n")
    first = t.index("set role portico_app;")
    t = t[:first] + ":to_scanner" + t[first + len("set role portico_app;"):]
    # the second "set role portico_app;" is the E9 check (the app still cannot delete directly): it stays the app; list_tenant_ids is the scanner's
    t = t.replace("select set_config('app.tenant_id', '', false);\nselect s011_eq((select count(*) from list_tenant_ids()",
                  ":to_scanner\nselect set_config('app.tenant_id', '', false);\nselect s011_eq((select count(*) from list_tenant_ids()")
    return t
transform("-- [E] The stale-intent sweep", "-- ===========================================================================\n-- [F]", e)

# ---- [F] the verdict ----
def f(t):
    t = t.replace("\nreset role;\n", "\n:to_priv\n")
    # F1 (the app cannot set scan_status directly) is the app; everything after it is the scanner
    t = t.replace("'[F1] portico_app still cannot set scan_status directly');\n", "'[F1] portico_app still cannot set scan_status directly');\n:to_scanner\n", 1)
    # later "set role portico_app;" lines: the one before the kd3 fixture (issue_upload_intent / public_submit) is the app, the others the scanner
    parts = t.split("set role portico_app;")
    out = parts[0]
    for k, rest in enumerate(parts[1:], 1):
        is_fixture = rest.lstrip().startswith("select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);\nselect storage_key as kd3")
        out += ("set role portico_app;" if is_fixture else ":to_scanner") + rest
    t = out
    # F17/F18: the worker's own session is anonymous; the request path may not call it at all
    old = "select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'ok', '[F18] a public (anonymous) session can record a verdict: the scanner runs in the upload request');"
    new = """select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'ok', '[F18] the scanner connection has no actor (an anonymous session) and can record a verdict: that is how the worker runs');
-- The request path (portico_app) may not, whatever actor it is talked into: anonymous, staff or business, each 42501 scanner_only.
:to_app
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501: scanner_only%', '[F17] an ANONYMOUS request session on portico_app cannot record a verdict');
select set_config('app.actor_type', 'staff', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501: scanner_only%', '[F17] a STAFF request session on portico_app cannot record a verdict, whatever set_config says');
select set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501: scanner_only%', '[F17] a BUSINESS request session on portico_app cannot record a verdict');
select s011_like(s011_run($q$select * from list_pending_documents(current_setting('app.tenant_id')::uuid)$q$), 'err=42501%', '[F17] nor read the scan queue');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);"""
    assert old in t
    t = t.replace(old, new, 1)
    t = t.replace("'[F17] a staff actor can record a verdict (skipped)'", "'[F16b] a staff actor on the scanner connection can record a verdict (skipped): the actor check is only a tripwire'")
    return t
transform("-- [F] The audited scan verdict", "-- ===========================================================================\n-- [G]", f)

# ---- [I] a refused request cleans up what IT issued, inside its own transaction ----
a = s.index("select storage_key as i_own from issue_upload_intent")
b = s.index("select s011_eq((select count(*) from upload_intent where storage_key = :'i_own' and consumed_at is not null), 1")
i_new = """select storage_key as i_own from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \\gset
select submission_id as sid_i from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Replay I"}'::jsonb, array[:'i_own']::text[], 'replay-i-key-0123456789abc', null, 3, repeat('6', 64)) \\gset
select storage_key as i_older from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \\gset
-- One request = one transaction: a refused request issues its intents and removes them again before it ends.
begin;
select storage_key as i_replay from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \\gset
select count(*) as i_deleted from discard_own_upload_keys(:'ta'::uuid, array[:'i_own', :'i_replay', :'i_older']::text[]) \\gset
commit;
select s011_eq(:'i_deleted'::bigint, 1, '[I1] named with the original''s CONSUMED key and an intent from an EARLIER request, a replay''s cleanup deletes only what its OWN transaction issued, and reports only that');
:to_priv
select s011_eq((select count(*) from upload_intent where storage_key = :'i_older' and consumed_at is null), 1, '[I1] the earlier request''s unconsumed intent is untouched');
"""
s = s[:a] + i_new + s[b:]
s = s.replace("-- [I] Replay cleanup goes through the sweep function, which re-checks consumed_at (review item 2)",
              "-- [I] A refused request removes only the intents ITS OWN transaction issued (discard_own_upload_keys, review item 2)")

# ---- [K] ----
def k(t):
    t = t.replace("\nreset role;\n", "\n:to_priv\n").replace("set role portico_app;", ":to_scanner")
    return t
transform("-- [K] The verdict function", "-- ===========================================================================\n-- [L]", k)

# ---- [M8]-[M10]: known_storage_keys is the scanner's ----
a = s.index("-- known_storage_keys: a key the tenant has")
b = s.index("-- Cleanup.")
m = s[a:b]
m = m.replace("reset role;\nselect set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);\nset role portico_app;\n",
              ":to_priv\nselect set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);\n:to_app\n"
              "select storage_key as m_intent from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'm8iph') \\gset\n:to_scanner\n", 1)
m = m.replace("select storage_key as m_intent from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'm8iph') \\gset\nselect s011_eq((select count(*) from known_storage_keys(:'ta'::uuid, array[:'m_intent']",
              "select s011_eq((select count(*) from known_storage_keys(:'ta'::uuid, array[:'m_intent']", 1)
m = m.replace("reset role;\nselect s011_true((select has_function_privilege('portico_app', 'known_storage_keys(uuid, text[])', 'execute')\n                  and not has_function_privilege('public', 'known_storage_keys(uuid, text[])', 'execute')),\n  '[M10] known_storage_keys is executable by portico_app and not by PUBLIC');",
              ":to_priv\nselect s011_true((select has_function_privilege('portico_scanner', 'known_storage_keys(uuid, text[])', 'execute')\n                  and not has_function_privilege('portico_app', 'known_storage_keys(uuid, text[])', 'execute')\n                  and not has_function_privilege('public', 'known_storage_keys(uuid, text[])', 'execute')),\n  '[M10] known_storage_keys is executable by portico_scanner only');")
s = s[:a] + m + s[b:]
open(p, 'w').write(s)
print('ok')
