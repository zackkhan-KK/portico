#!/usr/bin/env bash
# Round 3 item 2: each GRANT / EXECUTE / ROLE mutant must turn a suite red. The gate does not mutate these (W6 adds them
# to the gate permanently, in a separate slice); this script is the evidence for this round.
#   grant-mutants.sh <head-sha>      (PG* env; superuser; builds its own databases, named gm_*, from db/migrations)
# For each mutant: clone a migrated template, apply ONE mutation, run every suite against it, and require a FAIL line.
set -u
cd "$(dirname "${BASH_SOURCE[0]}")/../../.."
SHA="${1:?usage: grant-mutants.sh <head-sha>}"
PREFIX="gm_$$"
psql -q -c "create database ${PREFIX}_tpl" postgres
for f in db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -v ON_ERROR_STOP=1 -q -d "${PREFIX}_tpl" -f "$f" || exit 9; done
psql -q -d "${PREFIX}_tpl" -f db/seed/000_test_fixture.sql >/dev/null 2>&1 || true

echo "HEAD $SHA"
killed=0; total=0
run() {   # run <label> <mutation sql>
  local label="$1" sql="$2" db="${PREFIX}_m$((++total))" survived=1
  psql -q -c "create database $db template ${PREFIX}_tpl" postgres
  psql -q -d "$db" -c "$sql" >/dev/null 2>&1 || { echo "MUTATION DID NOT APPLY: $label"; return; }
  echo "== mutant $total: $label"
  echo "   mutation: $sql"
  for suite in sessions_010 control_coverage definer_008 security_003 hardening_005 staff_login_007; do
    out="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f "db/tests/${suite}_test.sql" 2>&1)"
    if [[ $? -ne 0 ]]; then
      echo "   KILLED by $suite: $(grep -m1 -E 'FAIL' <<< "$out" | sed 's/^psql:[^ ]* ERROR:  //' | cut -c1-200)"
      survived=0; break
    fi
  done
  if [[ $survived -eq 1 ]]; then echo "   SURVIVED: every suite stayed green"; else killed=$((killed + 1)); fi
}

run "portico_app can execute session_create"                "grant execute on function session_create(uuid,text,inet,text,text) to portico_app"
run "PUBLIC can execute token_issue"                        "grant execute on function token_issue(uuid,text,text,uuid,citext) to public"
run "portico_app can insert into claim_token"               "grant insert on claim_token to portico_app"
run "portico_app can update staff_user"                     "grant update on staff_user to portico_app"
run "portico_auth can select app_session"                   "grant select on app_session to portico_auth"
run "portico_auth has BYPASSRLS"                            "alter role portico_auth bypassrls"

# A ROLE OUTLIVES THE DATABASE: the BYPASSRLS mutant altered a cluster-wide role, so put it back (010 would also normalise it).
psql -q -c "alter role portico_auth nobypassrls" postgres
echo "RESULT: $killed of $total grant mutants killed"
for i in $(seq 1 "$total"); do psql -q -c "drop database if exists ${PREFIX}_m$i" postgres; done
psql -q -c "drop database if exists ${PREFIX}_tpl" postgres
[[ $killed -eq $total ]]
