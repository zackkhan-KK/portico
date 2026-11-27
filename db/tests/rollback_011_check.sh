#!/usr/bin/env bash
# Proves db/rollback/011_down.sql does what it says, so a rollback is not a leap of faith.
# ROLLBACK_FILE overrides the file under test; it exists only to prove this check goes red against a rollback
# that does nothing.
#
# db/tests/rollback_011_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; the role must be a
# superuser. Steps, each asserted:
#   1. apply db/migrations/*.sql and run submit_v2_011_test.sql: green (control);
#   2. run db/rollback/011_down.sql, then run it AGAIN (idempotent);
#   3. run submit_v2_011_test.sql: it must FAIL, and the first failure must be [A1] (payload_hash gone);
#   4. the pre-011 state is back: the 004 signatures exist, owned by portico_definer, search_path pinned, executable by
#      portico_app only; the five functions 011 added are gone and the two it changed are back; the three columns are gone; the three 011 definer
#      policies are gone; portico_definer has no DELETE anywhere again and no access to submission_document;
#   5. re-applying 011 brings the suite back green with the same pass count (reversible).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: rollback_011_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
SUITE=db/tests/submit_v2_011_test.sql
fail() { echo "ROLLBACK CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }

# 0. the state BEFORE 011: migrations below 011, then the previous 990. Recorded as data, so the check never hard-codes a count.
snapshot() { q "select md5(string_agg(p.oid::regprocedure::text || ':' || coalesce(p.proacl::text, '') || ':' || pg_get_userbyid(p.proowner), ',' order by p.oid::regprocedure::text)) || ' ' || count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef"; }
for f in db/migrations/*.sql; do
  [[ "$(basename "$f")" < "011" ]] || continue
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null
done
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_before_011.sql >/dev/null
state_before="$(snapshot)"
# The EXECUTE pin as a row of its own (role_execute_pin, sorted): the lists 990 records are the contract, so a rollback that leaves one of them different is named as such.
pin() { q "select 'pin|' || count(*) || '|' || coalesce(md5(string_agg(role_name || ':' || signature, ',' order by role_name, signature)), '') from role_execute_pin"; }
pin_before="$(pin)"
for f in db/migrations/*.sql; do
  [[ "$(basename "$f")" < "011" ]] && continue
  PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "$f" >/dev/null
done

# 1. control: green before the rollback
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "the suite is not green BEFORE the rollback: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
before="$(grep -c 'NOTICE:  pass  ' <<< "$out")"

# 2. down, twice
# Newest first (docs/reviews/W5.1-round3.md): 013_down, 012_down, 990_down, 011_down, then the previous 990.
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/013_down.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/012_down.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_down.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f "${ROLLBACK_FILE:-db/rollback/011_down.sql}" || fail "011_down.sql is not idempotent"
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/rollback/990_before_011.sql

# 3. the suite must now fail, on [A1]
set +e
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)"; status=$?
set -e
[[ $status -ne 0 ]] || fail "submit_v2_011_test.sql still PASSES after the rollback"
first="$(grep -m1 'ERROR:' <<< "$out" || true)"
[[ "$first" == *"[A1]"* ]] || fail "the suite failed, but not on [A1]; first error: $first"

# 4. the pre-011 state is back
for sig in 'issue_upload_intent(uuid,text,bigint,text)' 'public_submit(uuid,text,jsonb,jsonb,text[],text,inet)'; do
  [[ "$(q "select count(*) from pg_proc p where p.oid = to_regprocedure('$sig') and p.prosecdef and pg_get_userbyid(p.proowner) = 'portico_definer' and p.proconfig @> array['search_path=pg_catalog, public, pg_temp'] and has_function_privilege('portico_app', p.oid, 'execute') and not has_function_privilege('public', p.oid, 'execute')")" == 1 ]] \
    || fail "$sig is not back as a pinned definer function owned by portico_definer, executable by portico_app only"
done
for sig in 'issue_upload_intent(uuid,text,bigint,text,text,text)' 'public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)' 'list_tenant_ids()' \
           'record_upload_refusal(uuid,text,text)' 'list_tenants_with_pending()' 'list_unconsumed_upload_keys(uuid,interval)' 'delete_unconsumed_upload_keys(uuid,text[],interval)' 'known_storage_keys(uuid,text[])' 'set_document_scan_status(uuid,text,text)' 'list_pending_documents(uuid,timestamp with time zone,uuid)' 'delete_own_unconsumed_upload_keys(uuid,text[])'; do
  [[ "$(q "select to_regprocedure('$sig') is null")" == t ]] || fail "$sig still exists after the rollback"
done
[[ "$(q "select count(*) from information_schema.columns where (table_name = 'submission' and column_name = 'payload_hash') or (table_name = 'upload_intent' and column_name in ('filename','checksum'))")" == 0 ]] \
  || fail "a column added by 011 remains"
[[ "$(q "select count(*) from pg_policies where (tablename = 'upload_intent' and policyname = 'definer_delete') or (tablename = 'submission_document' and policyname in ('definer_select','definer_update'))")" == 0 ]] \
  || fail "a policy added by 011 remains"
[[ "$(q "select count(*) from pg_trigger where tgname like 'submission_document_scan_guard%'")" == 0 ]] || fail "a scan_status trigger added by 011 remains"
[[ "$(q "select to_regprocedure('submission_document_scan_guard()') is null")" == t ]] || fail "the scan_status trigger function remains"
[[ "$(q "select count(*) from pg_constraint where conname = 'submission_document_checksum_check'")" == 0 ]] || fail "the document checksum check remains"
[[ "$(q "select to_regclass('upload_intent_sweep_idx') is null")" == t ]] || fail "the sweep index remains"
[[ "$(q "select to_regclass('upload_intent_quota_idx') is null")" == t ]] || fail "the quota index remains"
[[ "$(q "select to_regclass('submission_document_pending_idx') is null")" == t ]] || fail "the pending-documents index remains"
[[ "$(q "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'public' and c.relkind = 'r' and has_table_privilege('portico_definer', c.oid, 'delete')")" == 0 ]] \
  || fail "portico_definer still has DELETE somewhere"
[[ "$(q "select has_table_privilege('portico_definer', 'submission_document', 'select') or has_column_privilege('portico_definer', 'submission_document', 'scan_status', 'update')")" == f ]] \
  || fail "portico_definer still has access to submission_document beyond INSERT"
[[ "$(pin)" == "$pin_before" ]] \
  || fail "after 011_down and the previous 990 the EXECUTE pin (role_execute_pin) is not the one before 011 (before: $pin_before; now: $(pin))"
[[ "$(snapshot)" == "$state_before" ]] \
  || fail "after 011_down and the previous 990 the definer functions, their owners and their EXECUTE lists are not exactly the state before 011 (before: $state_before; now: $(snapshot))"

# 5. reversible: 011 again, suite green again
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/011_submit_v2.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/012_export.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/013_export_worker.sql
PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" -f db/migrations/990_role_grants.sql
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" -f "$SUITE" 2>&1)" || fail "the suite is not green after re-applying 011: $(grep -m1 -E 'FAIL|ERROR' <<< "$out")"
after="$(grep -c 'NOTICE:  pass  ' <<< "$out")"
[[ "$before" == "$after" ]] || fail "pass count differs after re-applying 011 ($before before, $after after)"

echo "rollback_011: down is idempotent, the suite fails on [A1] after it, the 004 signatures and 008 matrix are back, 011 re-applies ($after passes)"
