p = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/db/tests/submit_v2_011_test.sql'
s = open(p).read()
a = s.index("-- The SECOND wall, tested on its own")
b = s.index(":to_scanner", a) + len(":to_scanner")
new = """-- The SECOND wall, tested on its own: a login that is NOT portico_scanner but DOES hold EXECUTE (a throwaway probe role, granted it here) is still
-- refused inside the function. (A superuser would pass pg_has_role, so a superuser is not the probe.)
:to_priv
do $probe$ begin if not exists (select 1 from pg_roles where rolname = 's011_probe') then create role s011_probe nologin; end if; end $probe$;
grant usage on schema public to s011_probe;
grant execute on function set_document_scan_status(uuid, text, text), list_pending_documents(uuid) to s011_probe;
set session authorization s011_probe;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'staff', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501: scanner_only%', '[F17] a session that logged in as anything but portico_scanner is refused INSIDE the function too (session_user, which set_config cannot change), even holding EXECUTE and with a staff actor');
select s011_like(s011_run($q$select * from list_pending_documents(current_setting('app.tenant_id')::uuid)$q$), 'err=42501: scanner_only%', '[F17] and so is the scan queue');
:to_priv
revoke execute on function set_document_scan_status(uuid, text, text), list_pending_documents(uuid) from s011_probe;
revoke usage on schema public from s011_probe;
drop role s011_probe;
:to_scanner"""
s = s[:a] + new + s[b:]
open(p, 'w').write(s)
print('ok')
