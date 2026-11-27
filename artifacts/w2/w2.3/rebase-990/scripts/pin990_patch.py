root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/'

# ---------------- 990 ----------------
p = root + 'db/migrations/990_role_grants.sql'
s = open(p).read()
def rep(old, new):
    global s
    assert old in s, old[:80]
    s = s.replace(old, new, 1)

rep("""--   portico_app   the request path: public forms, the tenant bootstrap, session_validate (the middleware), logout.""",
    """--   portico_app   the request path: public forms, the tenant bootstrap, session_validate (the middleware), logout.
--   portico_scanner  the scan and sweep WORKER (ConnectionStrings:Scanner), which never serves a request: it records scan verdicts
--                 (set_document_scan_status, which also checks session_user), lists the pending documents, walks the tenants, and
--                 runs the intent sweep and the orphan reconcile. The request path cannot record a verdict.""")
rep("""  if (select count(*) from pg_roles where rolname in ('portico_definer', 'portico_app', 'portico_auth')) <> 3 then
    raise exception '990 needs portico_definer, portico_app and portico_auth: apply 002, 008 and 010 first';""",
    """  if (select count(*) from pg_roles where rolname in ('portico_definer', 'portico_app', 'portico_auth', 'portico_scanner')) <> 4 then
    raise exception '990 needs portico_definer, portico_app, portico_auth and portico_scanner: apply 002, 008, 010 and 011 first';""")
rep("""    ['portico_app',  'issue_upload_intent(uuid,text,bigint,text)'],""",
    """    ['portico_app',  'discard_own_upload_keys(uuid,text[])'],
    ['portico_app',  'issue_upload_intent(uuid,text,bigint,text,text,text)'],""")
rep("""    ['portico_app',  'public_submit(uuid,text,jsonb,jsonb,text[],text,inet)'],""",
    """    ['portico_app',  'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)'],""")
rep("""    ['portico_auth', 'token_issue(uuid,text,text,uuid,citext)']
  ];""", """    ['portico_auth', 'token_issue(uuid,text,text,uuid,citext)'],

    ['portico_scanner', 'delete_unconsumed_upload_keys(uuid,text[],interval)'],
    ['portico_scanner', 'known_storage_keys(uuid,text[])'],
    ['portico_scanner', 'list_pending_documents(uuid)'],
    ['portico_scanner', 'list_tenant_ids()'],
    ['portico_scanner', 'list_unconsumed_upload_keys(uuid,interval)'],
    ['portico_scanner', 'set_document_scan_status(uuid,text,text)']
  ];""")
rep("""  roles text[] := array['portico_app', 'portico_auth'];
begin
  if exists (select 1 from pg_roles where rolname = 'portico_scanner') then roles := roles || 'portico_scanner'; end if;""",
    """  roles text[] := array['portico_app', 'portico_auth', 'portico_scanner'];
begin""")
open(p, 'w').write(s)

# ---------------- setup.sh: the third login ----------------
p = root + 'setup.sh'
s = open(p).read()
rep("""if [[ -z "${PORTICO_AUTH_PASSWORD:-}" ]]; then""",
    """for pair in "APP:${PORTICO_APP_PASSWORD:-}" "AUTH:${PORTICO_AUTH_PASSWORD:-}"; do
  if [[ -n "${PORTICO_SCANNER_PASSWORD:-}" && -n "${pair#*:}" && "${pair#*:}" == "$PORTICO_SCANNER_PASSWORD" ]]; then
    echo "REFUSING: PORTICO_SCANNER_PASSWORD equals PORTICO_${pair%%:*}_PASSWORD. The three logins must use different passwords, held by different secrets." >&2
    exit 2
  fi
done
if [[ -z "${PORTICO_SCANNER_PASSWORD:-}" ]]; then
  echo "WARNING: PORTICO_SCANNER_PASSWORD is not set. portico_scanner stays NOLOGIN, so documents are never scanned (they stay pending and blocked) and the sweep does not run: the API refuses to start without ConnectionStrings:Scanner." >&2
fi
if [[ -z "${PORTICO_AUTH_PASSWORD:-}" ]]; then""")
rep("""export PORTICO_APP_PASSWORD PORTICO_AUTH_PASSWORD 2>/dev/null || true""", """export PORTICO_APP_PASSWORD PORTICO_AUTH_PASSWORD PORTICO_SCANNER_PASSWORD 2>/dev/null || true""")
rep("""  echo "    portico_auth may now log in (password from PORTICO_AUTH_PASSWORD)"
fi""", """  echo "    portico_auth may now log in (password from PORTICO_AUTH_PASSWORD)"
fi
if [[ -n "${PORTICO_SCANNER_PASSWORD:-}" ]]; then
  # 011 creates portico_scanner as NOLOGIN. It is the login behind ConnectionStrings:Scanner: no table privilege, and the only role
  # that may record a scan verdict or run the sweep. A DIFFERENT password from the other two logins.
  printf '%s\\n' '\\getenv pw PORTICO_SCANNER_PASSWORD' "alter role portico_scanner login password :'pw';" | psql -v ON_ERROR_STOP=1 -q -d "$DB"
  echo "    portico_scanner may now log in (password from PORTICO_SCANNER_PASSWORD)"
fi""")
open(p, 'w').write(s)
print('ok')
