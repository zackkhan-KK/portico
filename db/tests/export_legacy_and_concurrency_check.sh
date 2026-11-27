#!/usr/bin/env bash
# Two things about migration 012 that a single-session SQL suite cannot show.
#
#   db/tests/export_legacy_and_concurrency_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
#
# A. LEGACY ROWS (W5.1 round 1, blocker 1). Before 012 staff could write export_job freely, so a row can say anything. The database is
#    migrated to just before 012 (990 as it was), a tenant is planted with rows no honest path writes (a 'complete' row with a key under
#    ANOTHER tenant's prefix and a completion time ten years ahead, several open rows, a complete row without a key, a row with a
#    scope 012 does not allow), 012 is applied, and afterwards: no open or keyed row remains, every touched row is failed/'legacy'
#    with no key, ONE audit row per tenant carries the count, an untouched failed row is untouched, the status check is validated
#    while the scope/format check stays NOT VALID (an old row cannot satisfy it) and still refuses a new bad row. Then a job made
#    AFTER 012 survives a re-apply: the cleanup runs once.
# B. TWO SESSIONS (blocker 3). Session A requests an export and holds its transaction open; session B requests the same export while
#    A is open. B must WAIT on the unique index (not skip past it), and when A commits both have the SAME job id, B says already_open,
#    and exactly one open job exists. No advisory lock is involved: the index is the arbiter.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: export_legacy_and_concurrency_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
fail() { echo "EXPORT 012 LEGACY/CONCURRENCY CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }
work="$(mktemp -d)"
MIG="${MIGRATIONS_DIR:-db/migrations}"   # overridable only so db/tests/export_012_mutants.sh can run it against a mutated 012

# ---- A. before 012: plant legacy rows ----
for f in "$MIG"/*.sql; do [[ "$(basename "$f" | cut -c1-3)" > "011" ]] && continue; quiet -f "$f"; done
quiet -f db/rollback/990_before_012.sql
quiet <<'SQL'
insert into tenant (slug, name) values ('legacy-a', 'Legacy A'), ('legacy-b', 'Legacy B');
insert into staff_user (tenant_id, email, password_hash, display_name, role)
  select id, 'admin@' || slug || '.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug in ('legacy-a', 'legacy-b');
insert into export_job (tenant_id, requested_by, scope, format, status, storage_key, completed_at, row_count)
  select t.id, u.id, 'full', 'csv', 'complete', 'exports/' || o.id || '/planted.csv', now() + interval '10 years', 5
  from tenant t join staff_user u on u.tenant_id = t.id join tenant o on o.slug = 'legacy-b' where t.slug = 'legacy-a';   -- another tenant's prefix, a future time
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', s from tenant t join staff_user u on u.tenant_id = t.id, unnest(array['queued', 'queued', 'running']) s where t.slug = 'legacy-a';   -- three OPEN rows
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', 'complete' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-b';   -- complete, no key
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', 'failed' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-b';       -- already terminal: must stay as it is
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'documents', 'json', 'failed' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-b';  -- a scope 012 does not allow
SQL

# ---- apply 012 (the first time) and the current 990 ----
quiet -f "$MIG/012_export.sql" || fail "012 does not apply over the planted legacy rows: the one-time cleanup must close every open legacy row BEFORE the one-open-export index is built"
quiet -f "$MIG/990_role_grants.sql"

[[ "$(q "select count(*) from export_job where storage_key is not null or status in ('queued', 'running', 'complete')")" == 0 ]] \
  || fail "a legacy row is still open, complete or keyed after 012"
[[ "$(q "select count(*) from export_job where failure_code = 'legacy' and status = 'failed' and storage_key is null")" == 5 ]] \
  || fail "expected 5 rows marked failed/legacy with no key (1 planted complete+key, 3 open, 1 complete without key), got $(q "select count(*) from export_job where failure_code = 'legacy'")"
[[ "$(q "select count(*) from export_job where status = 'failed' and failure_code is null")" == 2 ]] \
  || fail "the two rows that were already terminal were touched"
[[ "$(q "select count(*) from audit_event where action = 'export.legacy_cleanup'")" == 2 ]] || fail "expected ONE audit row per affected tenant (2)"
[[ "$(q "select (after->>'rows')::int from audit_event e join tenant t on t.id = e.tenant_id where e.action = 'export.legacy_cleanup' and t.slug = 'legacy-a'")" == 4 ]] \
  || fail "the audit row for legacy-a does not carry the count 4"
[[ "$(q "select convalidated from pg_constraint where conname = 'export_job_complete_has_key_check'")" == t ]] || fail "the status check was not validated"
[[ "$(q "select convalidated from pg_constraint where conname = 'export_job_scope_format_check'")" == f ]] \
  || fail "the scope/format check should stay NOT VALID while an old row (documents/json) cannot satisfy it"
if "${PSQL[@]}" -c "insert into export_job (tenant_id, requested_by, scope, format) select t.id, u.id, 'documents', 'csv' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-a'" 2>/dev/null; then
  fail "a NOT VALID scope/format check let a NEW bad row in: it must still be enforced for new rows"
fi

# ---- the cleanup runs ONCE: a job made after 012 survives a re-apply ----
quiet -c "insert into export_job (tenant_id, requested_by, scope, format, status) select t.id, u.id, 'full', 'csv', 'queued' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-a'"
quiet -f "$MIG/012_export.sql"
[[ "$(q "select count(*) from export_job where status = 'queued'")" == 1 ]] || fail "re-applying 012 touched a job made after the first application"
[[ "$(q "select count(*) from audit_event where action = 'export.legacy_cleanup'")" == 2 ]] || fail "re-applying 012 wrote a second cleanup audit row"

# ---- B. two sessions ----
quiet -c "update export_job set status = 'failed' where status in ('queued', 'running')"
quiet -c "insert into tenant (slug, name) values ('conc', 'Concurrency')"
quiet -c "insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'admin@conc.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug = 'conc'"
T="$(q "select id from tenant where slug = 'conc'")"
S="$(q "select id from staff_user where email = 'admin@conc.test'")"

session() {   # $1 = label, $2 = seconds to hold the transaction open before commit
  cat > "$work/$1.sql" <<SQL
\\set ON_ERROR_STOP on
begin;
set role portico_app;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$S', true) \\g /dev/null
select extract(epoch from clock_timestamp()) as t0 \\gset
select job_id::text as job_id, already_open::text as already_open from export_request('$T'::uuid, 'full', 'csv') \\gset
select extract(epoch from clock_timestamp()) - :t0 as waited \\gset
select pg_sleep($2);
commit;
\\echo RESULT $1 :job_id :already_open :waited
SQL
  psql -X -q -At -d "$DBN" -f "$work/$1.sql" > "$work/$1.out" 2>&1
}
session A 3 &
pidA=$!
# Start B once A has its row (A holds the transaction open for 3 s), then wait until a backend is ACTUALLY waiting on a lock before going on:
# the check is about B waiting on the unique index, so it observes the wait instead of guessing a delay.
# (A's row is uncommitted and so invisible to this connection; A is observable as the backend that has reached its pg_sleep.)
for _ in $(seq 1 200); do
  [[ "$(q "select count(*) from pg_stat_activity where datname = current_database() and state = 'active' and query like 'select pg_sleep%'")" -ge 1 ]] && break
  sleep 0.05
done
session B 0 &
pidB=$!
waiting=0
for _ in $(seq 1 100); do
  [[ "$(q "select count(*) from pg_stat_activity where wait_event_type = 'Lock' and datname = current_database()")" -ge 1 ]] && { waiting=1; break; }
  sleep 0.05
done
[[ $waiting -eq 1 ]] || fail "no backend was ever seen waiting on a lock: session B did not queue behind A's row"
wait "$pidA" || fail "session A failed: $(cat "$work/A.out")"
wait "$pidB" || fail "session B failed: $(cat "$work/B.out")"
read -r _ _ jobA openA waitedA < <(grep '^RESULT' "$work/A.out")
read -r _ _ jobB openB waitedB < <(grep '^RESULT' "$work/B.out")
[[ -n "${jobA:-}" && "$jobA" == "$jobB" ]] || fail "the two sessions did not get the same job (A=$jobA B=$jobB)"
[[ "$openA" == false && "$openB" == true ]] || fail "expected A new and B already_open (A=$openA B=$openB)"
awk -v w="$waitedB" 'BEGIN { exit !(w >= 1.0) }' || fail "B did not wait on the unique index (it returned after ${waitedB}s while A held the row for 3s)"
[[ "$(q "select count(*) from export_job where tenant_id = '$T' and status in ('queued', 'running')")" == 1 ]] || fail "more than one open job after two concurrent requests"

# ---- C. the open cap under parallel opens: 4 opens recorded, three sessions open at once, exactly ONE more succeeds ----
quiet -c "update export_job set status = 'failed' where tenant_id = '$T' and status in ('queued', 'running')"
J="$(q "insert into export_job (tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at, opens) values ('$T', '$S', 'full', 'csv', 'complete', 'exports/$T/' || gen_random_uuid() || '.csv', 3, now() - interval '5 minutes', 4) returning id" | head -1)"
opener() {   # $1 = label
  cat > "$work/$1.sql" <<SQL
begin;
set role portico_app;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$S', true) \\g /dev/null
select 'OPENED' from export_download_open('$T'::uuid, '$J'::uuid, 5);
commit;
SQL
  psql -X -q -At -d "$DBN" -f "$work/$1.sql" > "$work/$1.out" 2>&1 || true
}
opener O1 & opener O2 & opener O3 &
wait
ok="$(cat "$work"/O?.out | grep -c '^OPENED' || true)"
refused="$(cat "$work"/O?.out | grep -c 'export_open_limit' || true)"
[[ "$ok" == 1 && "$refused" == 2 ]] || fail "three parallel opens with 4 already recorded and a cap of 5 gave $ok success(es) and $refused refusal(s); expected exactly 1 and 2"
[[ "$(q "select opens from export_job where id = '$J'")" == 5 ]] || fail "the job's open count is not 5 after the parallel opens"
[[ "$(q "select count(*) from audit_event where action = 'export.downloaded' and entity_id = '$J'")" == 1 ]] || fail "expected one export.downloaded row for the one open that succeeded"

echo "export_012: legacy rows cleaned once (5 rows, 2 audit rows, status check validated, scope/format check NOT VALID but enforced), two concurrent sessions got ONE job (B waited ${waitedB}s on the index), and three parallel opens at 4 of 5 gave exactly one more"
