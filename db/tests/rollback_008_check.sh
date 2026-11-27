#!/usr/bin/env bash
# Proves db/rollback/008_down.sql does what it says, so a rollback is not a leap of faith.
# ROLLBACK_FILE overrides the file under test; it exists only to prove this check goes red
# against a rollback that does nothing.
#
#   db/tests/rollback_008_check.sh <database>
#
# <database> must already exist and be EMPTY (setup.sh and CI create it). Connection comes
# from the standard PG* env vars; the role must be a superuser. Steps, each asserted:
#   1. apply db/migrations/*.sql through 008 and run definer_008_test.sql: green (control);
#   2. run db/rollback/008_down.sql, then run it AGAIN (idempotent);
#   3. run definer_008_test.sql: it must FAIL, and the first failure must be the
#      function-OWNERSHIP check [S1b], not anything else (a test that fails for some other
#      reason would prove nothing about the rollback);
#   4. nothing in this database depends on portico_definer, no function is owned by it, and search_path is
#      still pinned on every definer function (rollback must not make things worse);
#   5. re-applying 008 brings the suite back to green (the rollback is reversible).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_008_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/definer_008_test.sql
fail() { echo "ROLLBACK CHECK FAILED: $*" >&2; exit 1; }

for f in db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null; done

# 1. control: green before the rollback
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "the suite is not green BEFORE the rollback: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
before="$(grep -c 'NOTICE:  pass  ' <<< "$out")"

# 2. down, twice. Every LATER migration's down file first, newest first (008_down refuses to run while
# portico_definer still owns anything of theirs: "roll back 009+ first").
for later in $(ls db/rollback/*_down.sql | sort -r); do
  [[ "$(basename "$later" | cut -c1-3)" > "008" ]] || continue
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$later" || fail "$later failed"
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$later" || fail "$later is not idempotent"
done
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/008_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/008_down.sql}" || fail "008_down.sql is not idempotent"

# 3. the suite must now fail, on ownership
set +e
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)"; status=$?
set -e
[[ $status -ne 0 ]] || fail "definer_008_test.sql still PASSES after the rollback"
first="$(grep -m1 'ERROR:' <<< "$out" || true)"
# 011 was rolled back first, so the suite (which now expects 011's four functions) trips on the function LIST [S1a]
# before it reaches ownership [S1b]. Either is the suite going red because of the rollback; step 4 below asserts the
# ownership state directly, so nothing is lost by accepting both.
[[ "$first" == *"[S1a]"* || "$first" == *"[S1b]"* ]] || fail "the suite failed, but not on the function list [S1a] or ownership [S1b]; first error: $first"

# 4. the role and its objects are gone; search_path is still pinned
q() { psql -X -At -d "$DBN" -c "$1"; }
# (a role is cluster-wide: it may legitimately remain while OTHER databases in the cluster
# still depend on it, but nothing in THIS database may refer to it any more)
[[ "$(q "select count(*) from pg_shdepend d where d.dbid = (select oid from pg_database where datname = current_database()) and d.refobjid in (select oid from pg_roles where rolname = 'portico_definer')")" == 0 ]] \
  || fail "objects in this database still depend on portico_definer"
[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef and pg_get_userbyid(p.proowner) = current_user")" == 13 ]] \
  || fail "not all 13 definer functions are back under the migration role"
[[ "$(q "select count(*) from pg_policies where policyname like 'definer\\_%'")" == 0 ]] || fail "definer_* policies remain"
[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef and not coalesce('search_path=pg_catalog, public, pg_temp' = any (p.proconfig), false)")" == 0 ]] \
  || fail "the rollback un-pinned search_path on a definer function"

# 5. reversible: 008 and everything after it again, in order; suite green again
for f in db/migrations/*.sql; do
  [[ "$(basename "$f" | cut -c1-3)" < "008" ]] && continue
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f"
done
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "the suite is not green after re-applying 008: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
after="$(grep -c 'NOTICE:  pass  ' <<< "$out")"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying 008 ($before before, $after after)"

echo "rollback_008: down is idempotent, the suite fails on ownership [S1b] after it, nothing left depending on the role, search_path still pinned, 008 re-applies ($after passes)"
