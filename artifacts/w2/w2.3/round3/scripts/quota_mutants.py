"""Body mutants of the 011 quota, known_storage_keys and public_submit's file cap. Each applies ONE change to a copy of db/migrations/011_submit_v2.sql,
builds a fresh database from the migrations with that copy, runs db/tests/submit_v2_011_test.sql, and reports KILLED (the suite failed) or SURVIVED.
Run from the repository root with PGHOST/PGPORT/PGUSER/PGPASSWORD set:  python3 artifacts/w2/w2.3/round3/scripts/quota_mutants.py <out file>
(artifacts/w2/w2.4/scripts/sqlsuite.sh is the runner's database builder.) The first line of the log is git rev-parse HEAD, the second the command."""
import os, subprocess, sys

root = subprocess.run(['git', 'rev-parse', '--show-toplevel'], capture_output=True, text=True).stdout.strip()
out = sys.argv[1]
src = open(root + '/db/migrations/011_submit_v2.sql').read()
head = subprocess.run(['git', 'rev-parse', 'HEAD'], capture_output=True, text=True, cwd=root).stdout.strip()

ip_q = "u.consumed_at is null and u.expires_at > now() and u.ip_hash = p_ip_hash;"
mutants = [
    ('Q1 the per-source check is gone', "  if p_ip_hash is not null then\n    select count(*) filter", "  if false then\n    select count(*) filter", 'killed'),
    ('Q2 per-source count compares > instead of >= (allows 51)', "if v_n >= 50 or", "if v_n > 50 or", 'killed'),
    ('Q3 per-source bytes cap raised to 5 GiB', "v_bytes + p_max_bytes > 209715200", "v_bytes + p_max_bytes > 5368709120", 'killed'),
    ('Q4 per-source counts consumed intents too', ip_q, ip_q.replace('u.consumed_at is null and ', ''), 'killed'),
    ('Q5 per-source COUNT covers intents of any age', "select count(*) filter (where u.expires_at > now() + interval '23 hours'), coalesce(sum(u.max_bytes), 0) into v_n, v_bytes\n    from upload_intent u", "select count(*), coalesce(sum(u.max_bytes), 0) into v_n, v_bytes\n    from upload_intent u", 'killed'),
    ('Q6 the tenant cap compares > instead of >=', "if v_n >= 2000 or", "if v_n > 2000 or", 'killed'),
    ('Q7 the tenant byte cap raised to 50 GiB', "v_bytes + p_max_bytes > 5368709120 then", "v_bytes + p_max_bytes > 53687091200 then", 'killed'),
    ('Q8 known_storage_keys: the function drops its own tenant filter (intent side)', "select u.storage_key from upload_intent u where u.tenant_id = p_tenant and u.storage_key = any(p_keys)", "select u.storage_key from upload_intent u where u.storage_key = any(p_keys)", 'killed'),
    ('Q9 known_storage_keys forgets documents', "    union\n    select d.storage_key from submission_document d where d.tenant_id = p_tenant and d.storage_key = any(p_keys);", "    ;", 'killed'),
    ('Q10 the per-source BYTES count only the last hour', "u.expires_at > now() and u.ip_hash = p_ip_hash", "u.expires_at > now() + interval '23 hours' and u.ip_hash = p_ip_hash", 'killed'),
    ('Q11 a submission may name any number of files', "cardinality(p_storage_keys) > 20", "cardinality(p_storage_keys) > 20000", 'killed'),
    ('Q12 the unused expiry index is not dropped', "drop index if exists upload_intent_expiry_idx;", "-- kept", 'killed'),
]
lines = [head, 'command: python3 artifacts/w2/w2.3/round3/scripts/quota_mutants.py ' + out, 'runner: db/tests/submit_v2_011_test.sql against a database built from db/migrations with ONE mutated copy of 011', '']
survived = 0
for name, old, new, expect in mutants:
    assert src.count(old) >= 1, name
    mutated = '/tmp/011_mutant_%d.sql' % os.getpid()
    open(mutated, 'w').write(src.replace(old, new, 1))
    db = 'w22_mq_%s_%d' % (name.split()[0].lower(), os.getpid())
    r = subprocess.run(['sh', root + '/artifacts/w2/w2.4/scripts/sqlsuite.sh', db, mutated], capture_output=True, text=True, cwd=root)
    res = [l for l in r.stdout.splitlines() if 'FAIL' in l or 'passes' in l]
    killed = any('FAIL' in l for l in res)
    survived += 0 if killed else 1
    lines.append(('KILLED   ' if killed else 'SURVIVED ') + name + '\n    ' + '\n    '.join(l[:230] for l in res))
lines.append('')
lines.append('result: %d mutants, %d killed, %d survived' % (len(mutants), len(mutants) - survived, survived))
open(root + '/' + out, 'w').write('\n'.join(lines) + '\n')
print('\n'.join(l for l in lines if l.startswith(('KILLED', 'SURVIVED', 'result'))))
