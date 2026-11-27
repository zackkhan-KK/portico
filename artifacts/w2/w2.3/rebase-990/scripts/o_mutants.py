import os, subprocess
root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8'
src = open(root + '/db/migrations/011_submit_v2.sql').read()
lst = "if p_older_than is null or p_older_than < interval '0' then raise exception 'invalid_interval' using errcode = '22023'; end if;   -- never list what has not expired"
dele = "if p_older_than is null or p_older_than < interval '0' then raise exception 'invalid_interval' using errcode = '22023'; end if;   -- never remove what has not expired"
muts = [
    ('O1 the list takes a negative interval', lst, '-- MUTANT'),
    ('O2 the sweep delete takes a negative interval', dele, '-- MUTANT'),
    ('O3 the sweep delete takes any number of keys', "if cardinality(p_keys) > 1000 then raise exception 'too_many_keys' using errcode = '22023'; end if;                                 -- the sweep lists at most 1000", '-- MUTANT'),
    ('O4 known_storage_keys takes any number of keys', "if cardinality(p_keys) > 1000 then raise exception 'too_many_keys' using errcode = '22023'; end if;                                 -- the reconcile pass asks in batches of at most 1000", '-- MUTANT'),
    ('O5 the request path delete takes any number of keys', "if cardinality(p_keys) > 20 then raise exception 'too_many_keys' using errcode = '22023'; end if;   -- a submission names at most 20 files", '-- MUTANT'),
    ('O6 the cap is 1001 not 1000 (off by one)', "if cardinality(p_keys) > 1000 then raise exception 'too_many_keys' using errcode = '22023'; end if;                                 -- the sweep lists at most 1000", "if cardinality(p_keys) > 1001 then raise exception 'too_many_keys' using errcode = '22023'; end if;"),
]
log = []
for name, old, new in muts:
    assert src.count(old) == 1, name
    f = '/tmp/011_omut_%d.sql' % os.getpid()
    open(f, 'w').write(src.replace(old, new, 1))
    r = subprocess.run(['sh', root + '/artifacts/w2/w2.4/scripts/sqlsuite.sh', 'w22_om_%s_%d' % (name.split()[0].lower(), os.getpid()), f], capture_output=True, text=True, cwd=root)
    res = [l[:200] for l in r.stdout.splitlines() if 'FAIL' in l or 'passes' in l]
    log.append(('KILLED   ' if any('FAIL' in l for l in res) else 'SURVIVED ') + name + '  ' + ' | '.join(res))
print('\n'.join(log))
