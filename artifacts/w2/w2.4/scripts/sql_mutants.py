"""Body mutants of db/migrations/011_submit_v2.sql (the 011-on-990 line): the quota, the keyset queue, known_storage_keys, the scanner wall, the 20-file cap and the
lock timeout. Each applies ONE change to a copy of the migration, builds a fresh database from db/migrations with that copy (artifacts/w2/w2.4/scripts/sqlsuite.sh),
runs db/tests/submit_v2_011_test.sql, and reports KILLED (the suite failed) or SURVIVED.
Run from the repository root with PGHOST/PGPORT/PGUSER/PGPASSWORD set (a superuser on a throwaway server):
    python3 artifacts/w2/w2.4/scripts/sql_mutants.py <out file>
The first line of the log is git rev-parse HEAD, the second git status --porcelain, the third the command."""
import os, subprocess, sys

root = subprocess.run(['git', 'rev-parse', '--show-toplevel'], capture_output=True, text=True).stdout.strip()
out = sys.argv[1]
src = open(root + '/db/migrations/011_submit_v2.sql').read()
head = subprocess.run(['git', 'rev-parse', 'HEAD'], capture_output=True, text=True, cwd=root).stdout.strip()

SESSION_USER_CHECK = "  if not pg_has_role(session_user, 'portico_scanner', 'member') then\n    raise exception 'scanner_only' using errcode = '42501';\n  end if;\n  if v_tenant is null then"
SRC_COUNT_FILTER = "filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash and u.created_at > now() - interval '1 hour')"
SRC_BYTES_FILTER = "coalesce(sum(u.max_bytes)      filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash), 0)"
AGG_WHERE = "where u.tenant_id = p_tenant and u.created_at > now() - interval '24 hours';"
mutants = [
    ('Q1 the per-source count check is gone', "if p_ip_hash is not null and v_src_n >= 50 then", "if false then"),
    ('Q2 per-source count compares > instead of >= (allows 51)', "v_src_n >= 50 then", "v_src_n > 50 then"),
    ('Q3 per-source bytes cap raised to 5 GiB', "v_src_bytes + p_max_bytes > 209715200", "v_src_bytes + p_max_bytes > 5368709120"),
    ('Q4 the counts go back to UNCONSUMED intents only (rounds 2 and 3)', AGG_WHERE, AGG_WHERE.replace("where u.tenant_id = p_tenant and", "where u.tenant_id = p_tenant and u.consumed_at is null and")),
    ('Q5 the per-source count window is 24 hours, not an hour', SRC_COUNT_FILTER, SRC_COUNT_FILTER.replace("interval '1 hour'", "interval '24 hours'")),
    ('Q6 the tenant cap compares > instead of >=', "if v_n >= 2000 then", "if v_n > 2000 then"),
    ('Q7 the tenant byte cap raised to 50 GiB', "v_bytes + p_max_bytes > 5368709120 then", "v_bytes + p_max_bytes > 53687091200 then"),
    ('Q8 known_storage_keys: the INTENT side drops its tenant filter', "select u.storage_key from upload_intent u where u.tenant_id = p_tenant and u.storage_key = any(p_keys)", "select u.storage_key from upload_intent u where u.storage_key = any(p_keys)"),
    ('Q9 known_storage_keys forgets documents', "    union\n    select d.storage_key from submission_document d where d.tenant_id = p_tenant and d.storage_key = any(p_keys);", "    ;"),
    ('Q10 the per-source BYTES count only the last hour', SRC_BYTES_FILTER, SRC_BYTES_FILTER.replace("u.ip_hash = p_ip_hash)", "u.ip_hash = p_ip_hash and u.created_at > now() - interval '1 hour')")),
    ('Q11 a submission may name any number of files', "cardinality(p_storage_keys) > 20", "cardinality(p_storage_keys) > 20000"),
    ('Q12 the unused expiry index is not dropped', "drop index if exists upload_intent_expiry_idx;", "-- kept"),
    ('Q13 known_storage_keys: the DOCUMENT side drops its tenant filter', "select d.storage_key from submission_document d where d.tenant_id = p_tenant and d.storage_key = any(p_keys);", "select d.storage_key from submission_document d where d.storage_key = any(p_keys);"),
    ('Q14 issue_upload_intent waits for the tenant lock for ever (no lock_timeout)', "  set lock_timeout = '3s'      -- the 008 pattern", "  -- MUTANT no lock_timeout      -- the 008 pattern"),
    ('Q15 delete_own_unconsumed_upload_keys may delete intents of any age (no created_at = now())', "      and u.created_at = now()                      -- now() is the TRANSACTION's start", "      and true                                      -- MUTANT"),
    ('Q16 set_document_scan_status: the session_user check is removed', SESSION_USER_CHECK, "  if v_tenant is null then"),
    ('Q17 list_pending_documents: the session_user check is removed', "begin\n  if not pg_has_role(session_user, 'portico_scanner', 'member') then\n    raise exception 'scanner_only' using errcode = '42501';\n  end if;\n  perform assert_session_tenant(p_tenant);\n  return query\n    select d.id, d.storage_key, d.byte_size, d.checksum, d.uploaded_at",
     "begin\n  perform assert_session_tenant(p_tenant);\n  return query\n    select d.id, d.storage_key, d.byte_size, d.checksum, d.uploaded_at"),
    ('R1 list_pending_documents ignores its keyset cursor', "      and (p_after_uploaded_at is null or (d.uploaded_at, d.id) > (p_after_uploaded_at, coalesce(p_after_id, '00000000-0000-0000-0000-000000000000'::uuid)))", "      and true"),
    ('R2 list_pending_documents pages of 100, not 200', "    order by d.uploaded_at, d.id\n    limit 200;", "    order by d.uploaded_at, d.id\n    limit 100;"),
    ('R3 the partial pending index is not created', "create index if not exists submission_document_pending_idx on submission_document (tenant_id, uploaded_at, id) where scan_status = 'pending';", "-- MUTANT: no pending index"),
    ('R4 the quota index is not created', "create index if not exists upload_intent_quota_idx on upload_intent (tenant_id, created_at) include (ip_hash, max_bytes);", "-- MUTANT: no quota index"),
    ('R5 the quota index does not INCLUDE the columns the aggregate reads (an index-only scan is not possible)', "on upload_intent (tenant_id, created_at) include (ip_hash, max_bytes);", "on upload_intent (tenant_id, created_at);"),
    ('H1 a byte-cap refusal carries the COUNT hint (the visitor would be told an hour, not a day)', "v_src_bytes + p_max_bytes > 209715200 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'source_bytes_24h'", "v_src_bytes + p_max_bytes > 209715200 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'source_count_1h'"),
    ('H2 a tenant-count refusal carries the SOURCE hint', "if v_n >= 2000 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'tenant_count_1h'", "if v_n >= 2000 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'source_count_1h'"),
    ('A1 record_upload_refusal accepts any reason', "if p_reason is null or p_reason not in ('source_count_1h', 'source_bytes_24h', 'tenant_count_1h', 'tenant_bytes_24h', 'lock_timeout') then", "if false then"),
    ('A2 record_upload_refusal writes for any tenant (no assert_session_tenant)', "  perform assert_session_tenant(p_tenant);\n  if p_reason is null", "  if p_reason is null"),
    ('T1 list_tenants_with_pending: the session_user check is removed', "begin\n  if not pg_has_role(session_user, 'portico_scanner', 'member') then\n    raise exception 'scanner_only' using errcode = '42501';\n  end if;\n  select coalesce(array_agg(t.id order by t.id)", "begin\n  select coalesce(array_agg(t.id order by t.id)"),
    ('T2 list_tenants_with_pending lists every tenant, pending documents or not', "if exists (select 1 from submission_document d where d.tenant_id = v_t and d.scan_status = 'pending') then", "if true then"),
]
tree = subprocess.run(['git', 'status', '--porcelain', '--untracked-files=normal', '--', '.', ':(exclude)artifacts/w2/w2.4/final'], capture_output=True, text=True, cwd=root).stdout.strip()
lines = [head, 'git status --porcelain (untracked files included, the output directory excluded): ' + (tree.replace('\n', ' | ') or 'clean'), 'command: python3 artifacts/w2/w2.4/scripts/sql_mutants.py ' + out, 'runner: db/tests/submit_v2_011_test.sql against a database built from db/migrations with ONE mutated copy of 011', '']
# The probe role's name carries the database's name (the same expression the suite uses), so each database has its OWN role and one clone's leftovers cannot clash with another's.
RELEASE = ("do $$ declare r text := 's011_probe_' || substr(md5(current_database()), 1, 10); begin if exists (select 1 from pg_roles where rolname = r) then execute format('drop owned by %I', r); end if; end $$")

def run_suite(db, migration):
    r = subprocess.run(['sh', root + '/artifacts/w2/w2.4/scripts/sqlsuite.sh', db, migration], capture_output=True, text=True, cwd=root)
    # The suite's probe role is cluster-wide: a database left with grants to it (a run that stopped before its own revoke) would make the NEXT run's `drop role`
    # fail. Release them here, so one mutant's failure can never be mistaken for another's result.
    subprocess.run(['psql', '-X', '-q', '-d', db, '-c', RELEASE], capture_output=True, text=True)
    lines_out = r.stdout.splitlines()
    passes = next((int(l.split(':')[1]) for l in lines_out if l.startswith('passes:')), -1)
    return lines_out, passes

# CONTROL: the unmutated migration must pass the whole suite, so a mutant that stops early for any OTHER reason cannot be read as a survivor.
control_file = '%s/011_control_%d.sql' % (os.environ.get('TMPDIR', '/tmp'), os.getpid())
open(control_file, 'w').write(src)
c_out, expected = run_suite('w24_m_control_%d' % os.getpid(), control_file)
assert expected > 0 and not any('ERROR' in l or 'FAIL' in l for l in c_out), 'the control (unmutated) run is not green: ' + ' | '.join(c_out)
lines.append('control: the unmutated migration passes the whole suite (%d passes)' % expected)
lines.append('')

survived = infra = 0
for name, old, new in mutants:
    assert src.count(old) == 1, (name, src.count(old))
    mutated = '%s/011_mutant_%d.sql' % (os.environ.get('TMPDIR', '/tmp'), os.getpid())
    open(mutated, 'w').write(src.replace(old, new, 1))
    db = 'w24_m_%s_%d' % (name.split()[0].lower(), os.getpid())
    suite_out, passes = run_suite(db, mutated)
    res = [l for l in suite_out if 'FAIL' in l or 'passes' in l or 'failed to apply' in l or 'ERROR' in l]
    # KILLED needs an ASSERTION to have failed (the suite raises `ERROR:  FAIL [label]`) AND fewer passes than the control. A migration that does not apply, or a run that stops
    # for any other reason, is INFRA: it says nothing about the suite.
    asserted = any('ERROR:  FAIL [' in l for l in res)
    if asserted and 0 <= passes < expected: verdict = 'KILLED   '
    elif not asserted and passes == expected and not any('ERROR' in l for l in res): verdict = 'SURVIVED '; survived += 1
    else: verdict = 'INFRA    '; infra += 1
    lines.append(verdict + name + '\n    ' + '\n    '.join(l[:230] for l in res))
lines.append('')
lines.append('result: %d mutants, %d killed, %d survived, %d infra' % (len(mutants), len(mutants) - survived - infra, survived, infra))
open(out if os.path.isabs(out) else root + '/' + out, 'w').write('\n'.join(lines) + '\n')
print('\n'.join(l for l in lines if l.startswith(('KILLED', 'SURVIVED', 'INFRA', 'control', 'result'))))
