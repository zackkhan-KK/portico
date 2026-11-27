#!/usr/bin/env bash
# Proves db/rollback/009_down.sql does what it says, so a rollback is not a leap of faith.
# ROLLBACK_FILE overrides the file under test; it exists only to prove this check goes red
# against a rollback that does nothing.
#
#   db/tests/rollback_009_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; the
# role must be a superuser. Steps, each asserted:
#   1. apply db/migrations/*.sql (through 009, and 008 if present) and run write_split_009_test.sql:
#      green (control);
#   2. run db/rollback/009_down.sql, then run it AGAIN (idempotent);
#   3. run write_split_009_test.sql: it must FAIL, and the first failure must be [B1], a business
#      approving its own submission, which is the headline hole 009 closes (a test that fails for
#      some other reason would prove nothing about the rollback);
#   4. the 002 state is back: submission_access and submission_document_access exist, none of 009's
#      policies remain, portico_app holds DELETE on submission, submission_document and business,
#      and 008's definer_* policies (if 008 is applied) are untouched;
#   5. re-applying 009 brings the suite back to green with the same pass count (reversible).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_009_check.sh <empty database>}"
# GUARD (bin/throwaway-guard.sh): see rollback_008_check.sh. Same refusals, before the first connection to $DBN.
. bin/throwaway-guard.sh
throwaway_refuse_unless_loopback
throwaway_refuse_unless_marked
throwaway_refuse_if_unexpected_databases
throwaway_refuse_unless_db_name "$DBN"
throwaway_refuse_unless_rig_database "$DBN"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/write_split_009_test.sql
fail() { echo "ROLLBACK CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }

for f in db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null; done
definer_before="$(q "select count(*) from pg_policies where policyname like 'definer\\_%'")"

# 1. control: green before the rollback
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "the suite is not green BEFORE the rollback: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
before="$(grep -c 'NOTICE:  pass  ' <<< "$out")"

# 2. down, twice
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/009_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/009_down.sql}" || fail "009_down.sql is not idempotent"

# 3. the suite must now fail, on [B1]
set +e
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)"; status=$?
set -e
[[ $status -ne 0 ]] || fail "write_split_009_test.sql still PASSES after the rollback"
first="$(grep -m1 'ERROR:' <<< "$out" || true)"
[[ "$first" == *"[B1]"* ]] || fail "the suite failed, but not on [B1]; first error: $first"

# 4. the 002 state is back
[[ "$(q "select count(*) from pg_policies where policyname in ('submission_access','submission_document_access')")" == 2 ]] \
  || fail "the 002 FOR ALL policies were not restored"
[[ "$(q "select count(*) from pg_policies where policyname in ('submission_select','submission_insert','submission_update','submission_insert_staff_only','submission_update_staff_only','submission_delete','submission_delete_staff_only','submission_document_select','submission_document_insert','submission_document_update','submission_document_delete','submission_document_insert_staff_only','submission_document_update_staff_only','submission_document_delete_staff_only')")" == 0 ]] \
  || fail "policies created by 009 remain"
for t in submission submission_document business; do
  [[ "$(q "select has_table_privilege('portico_app', '$t', 'DELETE')")" == t ]] || fail "portico_app has no DELETE on $t after the rollback"
done
[[ "$(q "select has_table_privilege('portico_app', 'submission_document', 'UPDATE')")" == t ]] || fail "portico_app has no table-level UPDATE on submission_document after the rollback"
[[ "$(q "select has_column_privilege('portico_app', 'submission', 'data', 'UPDATE')")" == t ]] || fail "portico_app cannot update submission.data after the rollback"
[[ "$(q "select count(*) from pg_policies where policyname like 'definer\\_%'")" == "$definer_before" ]] || fail "the rollback touched 008's definer_* policies"

# 5. reversible: 009 again, suite green again
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/009_business_write_split.sql
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "the suite is not green after re-applying 009: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
after="$(grep -c 'NOTICE:  pass  ' <<< "$out")"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying 009 ($before before, $after after)"

echo "rollback_009: down is idempotent, the suite fails on [B1] after it, the 002 policies and grants are back, 008's policies untouched, 009 re-applies ($after passes)"
