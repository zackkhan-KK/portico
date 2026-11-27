root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/'
p = root + 'db/tests/rollback_011_check.sh'
s = open(p).read()
def rep(old, new):
    global s
    assert old in s, old[:90]
    s = s.replace(old, new, 1)

rep("""for f in db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null; done""",
"""# 0. the state BEFORE 011: migrations below 011, then the previous 990. Recorded as data, so the check never hard-codes a count.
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
done""")
rep("""PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}" || fail "011_down.sql is not idempotent\"""",
"""PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_down.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}" || fail "011_down.sql is not idempotent"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_before_011.sql""")
s = s.replace("""[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef")" == 13 ]] \\
  || fail "the security definer function count is not back to 008's thirteen\"""",
"""[[ "$(snapshot)" == "$state_before" ]] \\
  || fail "after 011_down and the previous 990 the definer functions, their owners and their EXECUTE lists are not exactly the state before 011 (before: $state_before; now: $(snapshot))\"""")
s = s.replace("""'known_storage_keys(uuid,text[])' 'set_document_scan_status(uuid,text,text)'; do""",
              """'known_storage_keys(uuid,text[])' 'set_document_scan_status(uuid,text,text)' 'list_pending_documents(uuid)' 'delete_own_unconsumed_upload_keys(uuid,text[])'; do""")
rep("""PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/011_submit_v2.sql
""", """PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/011_submit_v2.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/990_role_grants.sql
""")
open(p, 'w').write(s)
print('ok')
