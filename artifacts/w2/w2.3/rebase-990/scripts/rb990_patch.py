import subprocess
root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/'

# ---- 011_down: the two functions 990 era adds; the old signatures keep their revoke from public, the GRANT is the previous 990's job ----
p = root + 'db/rollback/011_down.sql'
s = open(p).read()
old = "drop function if exists known_storage_keys(uuid, text[]);\n"
assert old in s
s = s.replace(old, old + "drop function if exists list_pending_documents(uuid);\ndrop function if exists delete_own_unconsumed_upload_keys(uuid, text[]);\n", 1)
old = "    execute format('grant execute on function %s to portico_app', f);\n"
assert old in s
s = s.replace(old, "    -- no GRANT here: who may execute what is 990's. Re-run the PREVIOUS 990 (db/rollback/990_before_011.sql) after this file.\n", 1)
s = s.replace("-- Tested by db/tests/rollback_011_check.sh. Roll back 011 BEFORE 008.",
              "-- ORDER (docs/reviews/role-grants-contract.md): 990_down, then THIS file, then 010_down, then 008_down; then re-run the previous 990 of each step\n"
              "-- (for this file: db/rollback/990_before_011.sql). portico_scanner, a cluster-wide login role other databases may use, is NOT dropped; this file revokes\n"
              "-- nothing from it because 990 does: it holds no table privilege and, after the previous 990, no EXECUTE.\n"
              "-- Tested by db/tests/rollback_011_check.sh. Roll back 011 BEFORE 008.")
open(p, 'w').write(s)

# ---- the previous 990, verbatim, for the rollback ----
prev = subprocess.run(['git', 'show', '2be8f1d:db/migrations/990_role_grants.sql'], capture_output=True, text=True, cwd=root).stdout
open(root + 'db/rollback/990_before_011.sql', 'w').write(
    "-- The 990 role-grants file as it was BEFORE 011 (W1.1b, 2be8f1d), kept so the rollback of 011 can restore the previous per-role EXECUTE\n"
    "-- lists exactly (docs/reviews/role-grants-contract.md, point 6). Applied by db/tests/rollback_011_check.sh after 011_down.sql; an operator\n"
    "-- rolling 011 back by hand does the same: apply 990_down.sql, 011_down.sql, then this file.\n"
    "-- If W1.1b's 990 changes before it merges, REFRESH THIS FILE FROM IT (git show <w1.1b merge>:db/migrations/990_role_grants.sql).\n\n" + prev)

# ---- rollback_011_check.sh: "equals the state before 011", not a number ----
p = root + 'db/tests/rollback_011_check.sh'
s = open(p).read()
old = """for f in db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null; done"""
assert old in s
new = """# 0. the state BEFORE 011: migrations below 011, then the previous 990. Recorded as data, so the check never hard-codes a count.
snapshot() { q "select md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, '') || ':' || pg_get_userbyid(p.proowner), ',' order by p.oid::regprocedure::text)) || ' ' || count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef"; }
for f in db/migrations/*.sql; do
  [[ "$(basename "$f")" < "011" ]] || continue
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null
done
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_before_011.sql >/dev/null
state_before="$(snapshot)"
for f in db/migrations/*.sql; do
  [[ "$(basename "$f")" < "011" ]] && continue
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null
done"""
s = s.replace(old, new, 1)
old = """PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}" || fail "011_down.sql not idempotent\""""
assert old in s, 'down block'
new = """PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_down.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}" || fail "011_down.sql not idempotent"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_before_011.sql"""
s = s.replace(old, new, 1)
old = """[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef")" == 13 ]] \\
  || fail "the security definer function count is not back to 008's thirteen\""""
assert old in s, 'count block'
new = """[[ "$(snapshot)" == "$state_before" ]] \\
  || fail "after 011_down and the previous 990 the definer functions, their owners and their EXECUTE lists are not exactly the state before 011 (before: $state_before; now: $(snapshot))\""""
s = s.replace(old, new, 1)
s = s.replace("""'list_unconsumed_upload_keys(uuid,interval)' 'delete_unconsumed_upload_keys(uuid,text[],interval)' 'known_storage_keys(uuid,text[])' 'set_document_scan_status(uuid,text,text)'; do""",
              """'list_unconsumed_upload_keys(uuid,interval)' 'delete_unconsumed_upload_keys(uuid,text[],interval)' 'known_storage_keys(uuid,text[])' 'set_document_scan_status(uuid,text,text)' 'list_pending_documents(uuid)' 'delete_own_unconsumed_upload_keys(uuid,text[])'; do""")
# 5: re-apply 011 AND 990
s = s.replace("""PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/011_submit_v2.sql
out=""", """PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/011_submit_v2.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/990_role_grants.sql
out=""")
open(p, 'w').write(s)
print('ok')
