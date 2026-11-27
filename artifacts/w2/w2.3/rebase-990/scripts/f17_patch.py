p = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/db/tests/submit_v2_011_test.sql'
s = open(p).read()
s = s.replace("'err=42501: scanner_only%', '[F17]", "'err=42501%', '[F17]")
s = s.replace("[F17] an ANONYMOUS request session on portico_app cannot record a verdict", "[F17] an ANONYMOUS request session on portico_app cannot record a verdict (no EXECUTE: the first wall)")
old = "select s011_like(s011_run($q$select * from list_pending_documents(current_setting('app.tenant_id')::uuid)$q$), 'err=42501%', '[F17] nor read the scan queue');"
assert old in s
s = s.replace(old, old + """
-- The SECOND wall, tested on its own: a session whose LOGIN is not the scanner, but which does hold EXECUTE (the superuser), is still refused inside the function.
:to_priv
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'staff', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501: scanner_only%', '[F17] a session that logged in as anything but portico_scanner is refused INSIDE the function too (session_user, which set_config cannot change), even with a staff actor and EXECUTE');
select s011_like(s011_run($q$select * from list_pending_documents(current_setting('app.tenant_id')::uuid)$q$), 'err=42501: scanner_only%', '[F17] and so is the scan queue');
:to_scanner""")
open(p, 'w').write(s)
print('ok')
