#!/usr/bin/env bash
# Things about migration 012 that a single-session SQL suite cannot show.
#
#   db/tests/export_legacy_and_concurrency_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required (it also creates and drops
# one scratch database, <database>_multi).
#
# A. LEGACY ROWS (W5.1 round 1, blocker 1). Before 012 staff could write export_job freely, so a row can say anything. The database is
#    migrated to just before 012 (990 as it was), a tenant is planted with rows no honest path writes (a 'complete' row with a key under
#    ANOTHER tenant's prefix and a completion time ten years ahead, an open row, a row with a scope 012 does not allow), 012 is applied,
#    and afterwards: no open or keyed row remains, every touched row is failed/'legacy' with no key, ONE audit row per tenant carries the
#    count, an untouched failed row is untouched, the status check is validated while the scope/format check stays NOT VALID (an old row
#    cannot satisfy it) and still refuses a new bad row. Then a job made AFTER 012 survives a re-apply: the cleanup runs once.
#    THE PLANT DOES NOT COLLIDE WITH THE SCHEMA: at most one open row per tenant and every complete row has a key, so a 012 whose cleanup
#    does nothing still BUILDS and is caught by the named FAIL below, not by an index-build or validate crash.
# A2. SEVERAL OPEN ROWS AND A COMPLETE ROW WITHOUT A KEY (scratch database): the cleanup must close all of them before the one-open-export
#    index is built and before the status check is validated, or 012 would not apply at all. (A 012 without the cleanup fails to apply there.)
# B. TWO SESSIONS (blocker 3). Session A requests an export and holds its transaction open; session B requests the same export while
#    A is open. B must WAIT on the unique index (not skip past it), and when A commits both have the SAME job id, B says already_open,
#    and exactly one open job exists. No advisory lock is involved: the index is the arbiter.
# C. THE OPEN CAP UNDER PARALLEL OPENS, DETERMINISTIC (round 3). Four opens are recorded and the cap is 5. O1 opens and HOLDS its transaction
#    (pg_sleep) with the job row locked; O2 and O3 are started only after O1 is seen running pg_sleep (by its own backend pid), and the check
#    waits until BOTH of them are seen waiting on a Lock (by THEIR pids only). Then O1 commits: exactly one open succeeded and two were refused.
# D. THE REQUEST CAP IS ONE NEW ROW UNDER TWO SESSIONS (round 3). With a cap of 1 and nothing open, two sessions request at once: exactly one
#    new job. RESIDUAL WINDOW, said plainly: the unique index only serialises while the winner's job is OPEN. If the winner's job left the
#    open state (a worker finished it) between the winner's commit and the loser waking, the loser's insert would succeed and the cap of 1
#    would be exceeded by one. That needs a worker, which does not exist yet; the worker half must re-check.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: export_legacy_and_concurrency_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
fail() { echo "EXPORT 012 LEGACY/CONCURRENCY CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }
work="$(mktemp -d)"
MULTI="${DBN}_multi"
cleanup() { psql -X -q -c "drop database if exists $MULTI" postgres >/dev/null 2>&1 || true; }
trap cleanup EXIT
MIG="${MIGRATIONS_DIR:-db/migrations}"   # overridable only so db/tests/export_012_mutants.sh can run it against a mutated 012

# Poll a condition (a command) for about 10 s.
until_true() { for _ in $(seq 1 200); do "$@" && return 0; sleep 0.05; done; return 1; }
pid_of() { local f="$work/$1.pid"; until_true test -s "$f" || return 1; tr -d '[:space:]' < "$f"; }
sleeping() { [[ "$(q "select count(*) from pg_stat_activity where pid = $1 and state = 'active' and query like 'select pg_sleep%'")" -ge 1 ]]; }
locked() { [[ "$(q "select count(*) from pg_stat_activity where pid = $1 and wait_event_type = 'Lock'")" -ge 1 ]]; }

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
  select t.id, u.id, 'full', 'csv', 'running' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-a';   -- ONE open row
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', 'queued' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-b';    -- ONE open row
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', 'failed' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-b';    -- already terminal: must stay as it is
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'documents', 'json', 'failed' from tenant t join staff_user u on u.tenant_id = t.id where t.slug = 'legacy-b';  -- a scope 012 does not allow
-- The round 1 signatures (before the caps became arguments). 012 must DROP them: creating the new signatures beside them would leave two
-- overloads of each function, one of them with no cap at all.
create function export_request(p_tenant uuid, p_scope text, p_format text) returns int language sql as 'select 1';
create function export_download_open(p_tenant uuid, p_job uuid) returns int language sql as 'select 1';
SQL

# ---- apply 012 (the first time) and the current 990 ----
quiet -f "$MIG/012_export.sql" || fail "012 does not apply over the planted legacy rows"
quiet -f "$MIG/013_export_worker.sql"      # the current 990 pins 013's ten worker and retention functions: they must exist before it runs
quiet -f "$MIG/990_role_grants.sql"

[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.proname in ('export_request', 'export_download_open')")" == 2 ]] \
  || fail "a round 1 overload of an export function survived 012 (it must drop them before it creates the new signatures: two overloads, one of them with no cap)"
[[ "$(q "select count(*) from export_job where storage_key is not null or status in ('queued', 'running', 'complete')")" == 0 ]] \
  || fail "a legacy row is still open, complete or keyed after 012 (the one-time cleanup did not run)"
[[ "$(q "select count(*) from export_job where failure_code = 'legacy' and status = 'failed' and storage_key is null")" == 3 ]] \
  || fail "expected 3 rows marked failed/legacy with no key (1 planted complete+key, 2 open), got $(q "select count(*) from export_job where failure_code = 'legacy'")"
[[ "$(q "select count(*) from export_job where status = 'failed' and failure_code is null")" == 2 ]] \
  || fail "the two rows that were already terminal were touched"
[[ "$(q "select count(*) from audit_event where action = 'export.legacy_cleanup'")" == 2 ]] || fail "expected ONE audit row per affected tenant (2)"
[[ "$(q "select (after->>'rows')::int from audit_event e join tenant t on t.id = e.tenant_id where e.action = 'export.legacy_cleanup' and t.slug = 'legacy-a'")" == 2 ]] \
  || fail "the audit row for legacy-a does not carry the count 2"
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

# ---- A2. several open rows and a complete row without a key, in a scratch database ----
psql -X -q -c "create database $MULTI" postgres || fail "could not create $MULTI"
mq() { PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$MULTI" "$@" >/dev/null; }
for f in "$MIG"/*.sql; do [[ "$(basename "$f" | cut -c1-3)" > "011" ]] && continue; mq -f "$f"; done
mq -f db/rollback/990_before_012.sql
mq <<'SQL'
insert into tenant (slug, name) values ('legacy-m', 'Legacy M');
insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'admin@legacy-m.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug = 'legacy-m';
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', s from tenant t join staff_user u on u.tenant_id = t.id, unnest(array['queued', 'queued', 'running']) s;   -- THREE open rows
insert into export_job (tenant_id, requested_by, scope, format, status)
  select t.id, u.id, 'full', 'csv', 'complete' from tenant t join staff_user u on u.tenant_id = t.id;                                       -- complete, no key
SQL
mq -f "$MIG/012_export.sql" || fail "A2: 012 does not apply over several open legacy rows and a complete row without a key: the cleanup must close them BEFORE the unique index is built and the status check validated"
[[ "$(psql -X -At -d "$MULTI" -c "select count(*) from export_job where status in ('queued', 'running', 'complete')")" == 0 ]] || fail "A2: an open or complete legacy row survived"
[[ "$(psql -X -At -d "$MULTI" -c "select count(*) from export_job where failure_code = 'legacy'")" == 4 ]] || fail "A2: expected all 4 rows marked legacy"
[[ "$(psql -X -At -d "$MULTI" -c "select (after->>'rows')::int from audit_event where action = 'export.legacy_cleanup'")" == 4 ]] || fail "A2: the single audit row does not carry the count 4"
[[ "$(psql -X -At -d "$MULTI" -c "select count(*) from pg_indexes where indexname = 'export_job_one_open_full_csv'")" == 1 ]] || fail "A2: the one-open-export index was not built"
psql -X -q -c "drop database if exists $MULTI" postgres

# ---- B. two sessions: the second waits on the unique index ----
quiet -c "update export_job set status = 'failed' where status in ('queued', 'running')"
quiet -c "insert into tenant (slug, name) values ('conc', 'Concurrency')"
quiet -c "insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'admin@conc.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug = 'conc'"
T="$(q "select id from tenant where slug = 'conc'")"
S="$(q "select id from staff_user where email = 'admin@conc.test'")"

# session <label> <seconds to hold the transaction open before commit> <tenant> <staff> <cap>
session() {
  cat > "$work/$1.sql" <<SQL
\\set ON_ERROR_STOP on
select pg_backend_pid() \\g $work/$1.pid
begin;
set role portico_app;
select set_config('app.tenant_id', '$3', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$4', true) \\g /dev/null
select extract(epoch from clock_timestamp()) as t0 \\gset
select job_id::text as job_id, already_open::text as already_open from export_request('$3'::uuid, 'full', 'csv', $5) \\gset
select extract(epoch from clock_timestamp()) - :t0 as waited \\gset
select pg_sleep($2);
commit;
\\echo RESULT $1 :job_id :already_open :waited
SQL
  psql -X -q -At -d "$DBN" -f "$work/$1.sql" > "$work/$1.out" 2>&1
}

# Run two sessions so that B starts only once A has its row (A's backend is seen running pg_sleep, by A's own pid) and then wait until B's OWN
# backend is seen waiting on a lock. A's row is uncommitted and so invisible to this connection: A is observable as the backend in pg_sleep.
two_sessions() {   # <tenant> <staff> <cap>
  rm -f "$work/A.pid" "$work/B.pid" "$work/A.out" "$work/B.out"   # a pid file left by an earlier round would name a backend that is long gone
  session A 3 "$1" "$2" "$3" &
  local pidA=$!
  local backendA; backendA="$(pid_of A)" || fail "session A never reported its backend pid"
  until_true sleeping "$backendA" || fail "session A (backend $backendA) never reached its pg_sleep: it did not get its row"
  session B 0 "$1" "$2" "$3" &
  local pidB=$!
  local backendB; backendB="$(pid_of B)" || fail "session B never reported its backend pid"
  until_true locked "$backendB" || fail "session B (backend $backendB) was never seen waiting on a lock: it did not queue behind A's row"
  wait "$pidA" || fail "session A failed: $(cat "$work/A.out")"
  wait "$pidB" || fail "session B failed: $(cat "$work/B.out")"
  read -r _ _ jobA openA waitedA < <(grep '^RESULT' "$work/A.out")
  read -r _ _ jobB openB waitedB < <(grep '^RESULT' "$work/B.out")
}

two_sessions "$T" "$S" 3
[[ -n "${jobA:-}" && "$jobA" == "$jobB" ]] || fail "the two sessions did not get the same job (A=$jobA B=$jobB)"
[[ "$openA" == false && "$openB" == true ]] || fail "expected A new and B already_open (A=$openA B=$openB)"
awk -v w="$waitedB" 'BEGIN { exit !(w >= 1.0) }' || fail "B did not wait on the unique index (it returned after ${waitedB}s while A held the row for 3s)"
[[ "$(q "select count(*) from export_job where tenant_id = '$T' and status in ('queued', 'running')")" == 1 ]] || fail "more than one open job after two concurrent requests"
waitedB_index="$waitedB"

# ---- C. the open cap under parallel opens, deterministic ----
quiet -c "update export_job set status = 'failed' where tenant_id = '$T' and status in ('queued', 'running')"
J="$(q "insert into export_job (tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at, opens) values ('$T', '$S', 'full', 'csv', 'complete', 'exports/$T/' || gen_random_uuid() || '.csv', 3, now() - interval '5 minutes', 4) returning id" | head -1)"
opener() {   # <label> <seconds to hold the transaction open after the open>
  cat > "$work/$1.sql" <<SQL
select pg_backend_pid() \\g $work/$1.pid
begin;
set role portico_app;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$S', true) \\g /dev/null
select 'OPENED' from export_download_open('$T'::uuid, '$J'::uuid, 5);
select pg_sleep($2);
commit;
SQL
  psql -X -q -At -d "$DBN" -f "$work/$1.sql" > "$work/$1.out" 2>&1 || true
}
opener O1 2 &
p1=$!
b1="$(pid_of O1)" || fail "O1 never reported its backend pid"
until_true sleeping "$b1" || fail "O1 (backend $b1) never reached its pg_sleep: its open did not happen"
opener O2 0 &
p2=$!
opener O3 0 &
p3=$!
b2="$(pid_of O2)" || fail "O2 never reported its backend pid"
b3="$(pid_of O3)" || fail "O3 never reported its backend pid"
until_true locked "$b2" || fail "O2 (backend $b2) was never seen waiting on the job row's lock: the opens are not serialised"
until_true locked "$b3" || fail "O3 (backend $b3) was never seen waiting on the job row's lock: the opens are not serialised"
wait "$p1" "$p2" "$p3"
ok="$(cat "$work"/O?.out | grep -c '^OPENED' || true)"
refused="$(cat "$work"/O?.out | grep -c 'export_open_limit' || true)"
[[ "$ok" == 1 && "$refused" == 2 ]] || fail "three opens with 4 already recorded and a cap of 5 gave $ok success(es) and $refused refusal(s); expected exactly 1 and 2"
grep -q '^OPENED' "$work/O1.out" || fail "the open that held the lock (O1) must be the one that succeeded: the others waited for it and then saw 5"
[[ "$(q "select opens from export_job where id = '$J'")" == 5 ]] || fail "the job's open count is not 5 after the parallel opens"
[[ "$(q "select count(*) from audit_event where action = 'export.downloaded' and entity_id = '$J'")" == 1 ]] || fail "expected one export.downloaded row for the one open that succeeded"

# ---- D. a cap of 1 under two sessions: exactly one new row ----
quiet -c "insert into tenant (slug, name) values ('cap1', 'Cap one')"
quiet -c "insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'admin@cap1.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug = 'cap1'"
T1="$(q "select id from tenant where slug = 'cap1'")"
S1="$(q "select id from staff_user where email = 'admin@cap1.test'")"
two_sessions "$T1" "$S1" 1
[[ -n "${jobA:-}" && "$jobA" == "$jobB" ]] || fail "D: with a cap of 1 the two sessions did not get the same job (A=$jobA B=$jobB)"
[[ "$(q "select count(*) from export_job where tenant_id = '$T1'")" == 1 ]] || fail "D: two concurrent requests with a cap of 1 made $(q "select count(*) from export_job where tenant_id = '$T1'") jobs, not exactly one"
[[ "$openA" == false && "$openB" == true ]] || fail "D: expected A new and B already_open (A=$openA B=$openB)"

echo "export_012: legacy rows cleaned once (3 rows, 2 audit rows, status check validated, scope/format check NOT VALID but enforced), several open rows closed before the index (scratch db), two concurrent sessions got ONE job (B waited ${waitedB_index}s on the index), three opens at 4 of 5 gave exactly one more with O2 and O3 seen waiting on the lock, and a cap of 1 under two sessions made exactly one row"
