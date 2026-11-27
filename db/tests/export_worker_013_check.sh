#!/usr/bin/env bash
# Things about migration 013 (the export worker) that a single-session SQL suite cannot show: what two sessions do at once.
#
#   db/tests/export_worker_013_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required. The worker's sessions are made with
# SET SESSION AUTHORIZATION portico_scanner (the functions check session_user), the request path's with SET ROLE portico_app.
#
# A. DOUBLE CLAIM, A QUEUED JOB. Session 1 claims the job and HOLDS its transaction (pg_sleep). Session 2, started only after session 1 is seen sleeping (by its own backend
#    pid), asks for a job too: it must get NOTHING, and it must get it NOW (within 1.5 s while session 1 still holds for 4 s): FOR UPDATE SKIP LOCKED skips the locked
#    row, it does not wait for it. After session 1 commits, the job is running with attempts = 1, and a third claim gets nothing (a live lease).
# B. DOUBLE CLAIM, AN EXPIRED LEASE (a crashed worker's job). Same, with the lease run out: exactly ONE of the two sessions gets attempt 2, the other nothing, and the
#    job's attempts is 2 (never 3).
# W. THE REQUEST CAP IS EXCEEDED BY NO WORKER (the residual window 012's header 7b described; closed by the recount after the insert in export_request). Cap of 1, nothing
#    open. Session A requests (its insert is UNCOMMITTED, so the unique index holds B back), then session B requests and is seen WAITING on a Lock (by its pid). Inside A's
#    own transaction the job is finished the way the worker leaves it (status complete, key, count: the owner writes it, because the worker cannot touch an uncommitted
#    row), and A commits. B wakes to find the index free and its insert succeeds: without the recount that is a SECOND job inside the 24 h cap of 1. With it B raises
#    export_rate_limited, its insert rolls back, and exactly ONE job exists.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: export_worker_013_check.sh <empty database>}"
MIG="${MIGRATIONS_DIR:-db/migrations}"   # overridable only so db/tests/export_013_mutants.sh can run it against a mutated chain
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
fail() { echo "EXPORT 013 CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }
work="$(mktemp -d)"
bg_pids=()
trap 'for p in "${bg_pids[@]:-}"; do kill "$p" 2>/dev/null || true; done' EXIT
until_true() { for _ in $(seq 1 300); do "$@" && return 0; sleep 0.05; done; return 1; }
pid_of() { until_true test -s "$work/$1.pid" || return 1; tr -d '[:space:]' < "$work/$1.pid"; }
sleeping() { [[ "$(q "select count(*) from pg_stat_activity where pid = $1 and state = 'active' and query like 'select pg_sleep%'")" -ge 1 ]]; }
locked() { [[ "$(q "select count(*) from pg_stat_activity where pid = $1 and wait_event_type = 'Lock'")" -ge 1 ]]; }
now_ms() { python3 -I -c 'import time; print(int(time.time()*1000))'; }

for f in "$MIG"/*.sql; do quiet -f "$f"; done
quiet <<'SQL'
insert into tenant (slug, name) values ('w13', 'Worker 013');
insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'admin@w13.test', 'HASH', 'Admin', 'staff_admin' from tenant where slug = 'w13';
SQL
T="$(q "select id from tenant where slug = 'w13'")"
S="$(q "select id from staff_user where email = 'admin@w13.test'")"

# one request as the staff admin (the request path); prints the job id
request() {   # request <cap>
  psql -X -qAt -v ON_ERROR_STOP=1 -d "$DBN" <<SQL
begin;
set local role portico_app;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$S', true);
select job_id from export_request('$T'::uuid, 'full', 'csv', $1);
commit;
SQL
}
# a claim as the worker: prints "<job> <attempt>" or nothing
claim_sql() {   # claim_sql <outfile> <hold seconds> <pidfile>
  cat <<SQL
set session authorization portico_scanner;
begin;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', '', true);
\\o $3
select pg_backend_pid();
\\o $1
select job_id || ' ' || attempt from export_claim('$T'::uuid, 60);
\\o
select pg_sleep($2);
commit;
SQL
}

# ---- A. double claim of a queued job ----
J="$(request 1000 | tail -n 1)"
[[ -n "$J" ]] || fail "A: the request made no job"
claim_sql "$work/a1.out" 4 "$work/a1.pid" > "$work/a1.sql"
psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/a1.sql" > /dev/null 2> "$work/a1.err" &
bg_pids+=("$!")
p1="$(pid_of a1)" || fail "A: session 1 never reported its pid"
until_true sleeping "$p1" || fail "A: session 1 was never seen holding its transaction"
claim_sql "$work/a2.out" 0 "$work/a2.pid" > "$work/a2.sql"
t0="$(now_ms)"
psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/a2.sql" > /dev/null 2> "$work/a2.err" || fail "A: session 2 failed: $(cat "$work/a2.err")"
t1="$(now_ms)"
[[ "$(xargs < "$work/a1.out")" == "$J 1" ]] || fail "A: session 1 did not get the job as attempt 1 (got: $(cat "$work/a1.out"))"
[[ ! -s "$work/a2.out" ]] || fail "A: DOUBLE CLAIM: session 2 also got a job ($(cat "$work/a2.out")) while session 1 held it"
(( t1 - t0 < 1500 )) || fail "A: session 2 WAITED $((t1 - t0)) ms for the locked row instead of skipping it (FOR UPDATE SKIP LOCKED)"
wait "${bg_pids[0]}" || fail "A: session 1 failed: $(cat "$work/a1.err")"
[[ "$(q "select status || ' ' || attempts from export_job where id = '$J'")" == "running 1" ]] || fail "A: the job is not running with attempts 1 after both sessions"
claim_sql "$work/a3.out" 0 "$work/a3.pid" > "$work/a3.sql"
psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/a3.sql" > /dev/null || fail "A: session 3 failed"
[[ ! -s "$work/a3.out" ]] || fail "A: a third claim got the job while its lease is live ($(cat "$work/a3.out"))"

# ---- B. double claim of an expired lease ----
quiet -c "update export_job set lease_until = now() - interval '1 second' where id = '$J'"
bg_pids=()
claim_sql "$work/b1.out" 4 "$work/b1.pid" > "$work/b1.sql"
psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/b1.sql" > /dev/null 2> "$work/b1.err" &
bg_pids+=("$!")
p1="$(pid_of b1)" || fail "B: session 1 never reported its pid"
until_true sleeping "$p1" || fail "B: session 1 was never seen holding its transaction"
claim_sql "$work/b2.out" 0 "$work/b2.pid" > "$work/b2.sql"
psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/b2.sql" > /dev/null 2> "$work/b2.err" || fail "B: session 2 failed: $(cat "$work/b2.err")"
wait "${bg_pids[0]}" || fail "B: session 1 failed: $(cat "$work/b1.err")"
got=0; [[ -s "$work/b1.out" ]] && got=$((got + 1)); [[ -s "$work/b2.out" ]] && got=$((got + 1))
[[ "$got" == 1 ]] || fail "B: $got of the two sessions got the expired job (exactly one must)"
[[ "$(xargs < "$work/b1.out")" == "$J 2" ]] || fail "B: the holder did not get attempt 2 (got: $(cat "$work/b1.out"))"
[[ "$(q "select attempts from export_job where id = '$J'")" == 2 ]] || fail "B: attempts is not 2 after the race"
quiet -c "update export_job set status = 'failed', failure_code = 'internal', lease_until = null where id = '$J'"

# ---- W. the cap holds when the first job is completed between two concurrent requests ----
bg_pids=()
quiet -c "delete from export_job where tenant_id = '$T'"
cat > "$work/wa.sql" <<SQL
begin;
set local role portico_app;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$S', true);
\\o $work/wa.pid
select pg_backend_pid();
\\o $work/wa.job
select job_id from export_request('$T'::uuid, 'full', 'csv', 1);
\\o
select pg_sleep(4);
reset role;
-- the job is finished the way the worker leaves it, inside A's own transaction (the worker cannot reach an uncommitted row)
update export_job set status = 'complete', storage_key = 'exports/$T/' || (select id from export_job where tenant_id = '$T') || '.zip', row_count = 0, completed_at = now() where tenant_id = '$T';
commit;
SQL
cat > "$work/wb.sql" <<SQL
begin;
set local role portico_app;
select set_config('app.tenant_id', '$T', true), set_config('app.actor_type', 'staff', true), set_config('app.staff_id', '$S', true);
\\o $work/wb.pid
select pg_backend_pid();
\\o
select job_id from export_request('$T'::uuid, 'full', 'csv', 1);
commit;
SQL
psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/wa.sql" > /dev/null 2> "$work/wa.err" &
bg_pids+=("$!")
pa="$(pid_of wa)" || fail "W: session A never reported its pid"
until_true sleeping "$pa" || fail "W: session A was never seen holding its uncommitted insert"
( psql -X -At -v ON_ERROR_STOP=1 -d "$DBN" -f "$work/wb.sql" > "$work/wb.out" 2> "$work/wb.err" || true ) &
bg_pids+=("$!")
pb="$(pid_of wb)" || fail "W: session B never reported its pid"
until_true locked "$pb" || fail "W: session B was never seen waiting on the unique index for A's uncommitted job"
wait "${bg_pids[0]}" || fail "W: session A failed: $(cat "$work/wa.err")"
wait "${bg_pids[1]}" || true
n="$(q "select count(*) from export_job where tenant_id = '$T'")"
[[ "$n" == 1 ]] || fail "W: THE CAP OF 1 WAS EXCEEDED: $n jobs exist after two concurrent requests with the first completed between them (B said: $(cat "$work/wb.out" "$work/wb.err" | tr '\n' ' '))"
grep -q 'export_rate_limited' "$work/wb.err" || fail "W: session B was not refused with export_rate_limited (B said: $(cat "$work/wb.out" "$work/wb.err" | tr '\n' ' '))"
[[ "$(q "select status from export_job where tenant_id = '$T'")" == complete ]] || fail "W: the one job is not the completed one"

echo "export_worker_013_check: a locked job is skipped, never waited for or claimed twice (queued and expired-lease); a cap of 1 holds with the first job completed between two requests"
