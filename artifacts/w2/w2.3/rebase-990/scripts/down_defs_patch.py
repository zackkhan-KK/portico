import subprocess, os
root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/'
env = dict(os.environ, PGHOST='127.0.0.1', PGPORT='55472', PGUSER='postgres', PGPASSWORD='w21pw')
db = 'w22_defs_%d' % os.getpid()
def psql(args, **kw):
    return subprocess.run(['psql', '-X', '-q', '-v', 'ON_ERROR_STOP=1'] + args, env=env, capture_output=True, text=True, **kw)
assert psql(['-c', 'create database ' + db, 'postgres']).returncode == 0
for f in sorted(os.listdir(root + 'db/migrations')):
    if f >= '011':
        continue
    r = psql(['-d', db, '-f', root + 'db/migrations/' + f])
    assert r.returncode == 0, (f, r.stderr[:300])
defs = []
for sig in ['public_submit(uuid,text,jsonb,jsonb,text[],text,inet)', 'issue_upload_intent(uuid,text,bigint,text)']:
    r = subprocess.run(['psql', '-X', '-At', '-d', db, '-c', f"select pg_get_functiondef('{sig}'::regprocedure)"], env=env, capture_output=True, text=True)
    assert r.returncode == 0 and r.stdout.strip(), r.stderr
    defs.append(r.stdout.strip().rstrip(';') + ';')
p = root + 'db/rollback/011_down.sql'
s = open(p).read()
a = s.index('create or replace function issue_upload_intent(')
b = s.index('do $r$', s.index('create or replace function public_submit('))
new = ('-- The two definitions below are the EXACT pre-011 ones (pg_get_functiondef of a database built from 001-010), so that rolling back to 009 and\n'
       '-- comparing function bodies (rollback_010_check) finds byte-identical text. Regenerate them the same way if 004 to 010 ever change them.\n'
       + defs[1] + '\n\n' + defs[0] + '\n\n')
s = s[:a] + new + s[b:]
# grants: only where no 990 exists (a database from before the role-grants file); with 990 present the previous 990 is re-run instead
old = "    -- no GRANT here: who may execute what is 990's. Re-run the PREVIOUS 990 (db/rollback/990_before_011.sql) after this file.\n"
assert old in s
s = s.replace(old, "    -- Who may execute what is 990's: re-run the PREVIOUS 990 (db/rollback/990_before_011.sql) after this file. Where there is NO 990 (the chain is\n"
                   "    -- being unwound to before 010), the request path gets the old signatures back, as 004 and 008 gave them.\n"
                   "    if to_regclass('public.role_execute_pin') is null and f in ('issue_upload_intent(uuid,text,bigint,text)'::regprocedure, 'public_submit(uuid,text,jsonb,jsonb,text[],text,inet)'::regprocedure) then\n"
                   "      execute format('grant execute on function %s to portico_app', f);\n"
                   "    end if;\n", 1)
open(p, 'w').write(s)
print('ok')
