#!/usr/bin/env bash
# W7 round 2 evidence runner. NOT YET RUN: Docker Desktop was down when this was written.
#
# Usage: PGHOST=127.0.0.1 PGPORT=<port> PGUSER=postgres PGPASSWORD=<pw> \
#        artifacts/w7/run-2/run-evidence.sh <out-dir> [<w1-ref>]
#   <w1-ref> defaults to branch worktree-agent-a4cb4570d05d845f7 (W1's 008, at 9684c6a when this was
#   written). Needs a superuser connection to a throwaway PostgreSQL 16 (your own `docker run --rm`).
#
# It writes one log per step into <out-dir>. It never prints "PASS" on its own: read the logs. Each
# step's last line is "psql_exit=N passes=P".
#
# Steps
#   1 red-main        write_split_009 against 001-007 only (no 009): must FAIL; every red listed
#   2 green-main009   write_split_009 against 001-007 + 009
#   3 green-008009    write_split_009 against 001-008 (W1 branch) + 009
#   4 cc-main009      control_coverage against 001-007 + 009
#   5 cc-008009       control_coverage against 001-008 + 009
#   6 cc-red-main     control_coverage against 001-007 (no 009): must FAIL at the 009 assertions
#   7 neuters         split-policy and grant neuters, one scratch database each, suite named per neuter
#   8 apply-twice     009 applied twice on 001-007 and on 001-008 (idempotence)
#   9 rollback        db/tests/rollback_009_check.sh on 001-007 and on 001-008, and against a no-op rollback
set -uo pipefail

OUT="${1:?usage: run-evidence.sh <out-dir> [<w1-ref>]}"
W1_REF="${2:-worktree-agent-a4cb4570d05d845f7}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
mkdir -p "$OUT"
SCRATCH="$(mktemp -d)"; trap 'rm -rf "$SCRATCH"' EXIT

mkdir -p "$SCRATCH/main" "$SCRATCH/main009" "$SCRATCH/w1" "$SCRATCH/w1009"
for f in "$ROOT"/db/migrations/00[1-7]_*.sql; do cp "$f" "$SCRATCH/main/"; cp "$f" "$SCRATCH/main009/"; done
cp "$ROOT/db/migrations/009_business_write_split.sql" "$SCRATCH/main009/"
git -C "$ROOT" archive "$W1_REF" db/migrations | tar -x -C "$SCRATCH/w1"
cp "$SCRATCH"/w1/db/migrations/*.sql "$SCRATCH/w1009/"
cp "$ROOT/db/migrations/009_business_write_split.sql" "$SCRATCH/w1009/"
# 001-008 only (the ref may already contain a 009: it is removed here, and replaced by this checkout's above)
mkdir -p "$SCRATCH/w108" && cp "$SCRATCH"/w1/db/migrations/00[1-8]_*.sql "$SCRATCH/w108/"
{ echo "W1 ref: $W1_REF"; git -C "$ROOT" rev-parse "$W1_REF"; ls "$SCRATCH/w1/db/migrations"; } > "$OUT/w1-ref.txt"

mkdb() { # <db> <migrations-dir>
  psql -X -q -d postgres -c "drop database if exists $1 with (force)" -c "create database $1" >/dev/null 2>&1
  for f in "$2"/*.sql; do
    PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$1" -f "$f" >/dev/null \
      || { echo "migration failed: $f"; return 1; }
  done
}
runsuite() { # <db> <suite> <log> [continue]   continue = keep going after a failed assertion, to list every red
  local out rc
  if [[ "${4:-}" == continue ]]; then
    out="$(grep -v 'ON_ERROR_STOP on' "$ROOT/db/tests/$2" | psql -X -q -d "$1" 2>&1)"; rc=$?
  else
    out="$(psql -X -v ON_ERROR_STOP=1 -d "$1" -f "$ROOT/db/tests/$2" 2>&1)"; rc=$?
  fi
  printf '%s\n' "$out" > "$3"
  echo "psql_exit=$rc passes=$(grep -c 'NOTICE:  pass  ' <<< "$out")" | tee -a "$3"
  grep -E 'FAIL' <<< "$out" | sed 's/^psql:[^ ]* //' | head -80 >> "$3.fails" || true
}

echo "== 1 red-main";       mkdb ev_a "$SCRATCH/main"     && runsuite ev_a write_split_009_test.sql "$OUT/1-red-main-write_split.log" continue
echo "== 1b red-008";       mkdb ev_h "$SCRATCH/w108"     && runsuite ev_h write_split_009_test.sql "$OUT/1b-red-008-write_split.log" continue
echo "== 2 green-main009";  mkdb ev_b "$SCRATCH/main009"  && runsuite ev_b write_split_009_test.sql "$OUT/2-green-main009-write_split.log"
echo "== 3 green-008009";   mkdb ev_c "$SCRATCH/w1009"    && runsuite ev_c write_split_009_test.sql "$OUT/3-green-008009-write_split.log"
echo "== 4 cc-main009";     mkdb ev_d "$SCRATCH/main009"  && runsuite ev_d control_coverage_test.sql "$OUT/4-cc-main009.log"
echo "== 5 cc-008009";      mkdb ev_e "$SCRATCH/w1009"    && runsuite ev_e control_coverage_test.sql "$OUT/5-cc-008009.log"
echo "== 6 cc-red-main";    mkdb ev_f "$SCRATCH/main"     && runsuite ev_f control_coverage_test.sql "$OUT/6-cc-red-main.log" continue

echo "== 8 apply-twice"
for pair in "main009:$SCRATCH/main009" "w1009:$SCRATCH/w1009"; do
  n="${pair%%:*}"; d="${pair#*:}"
  mkdb ev_g "$d" && PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d ev_g \
    -f "$ROOT/db/migrations/009_business_write_split.sql" > "$OUT/8-apply-twice-$n.log" 2>&1
  echo "apply-twice $n: exit=$?" | tee -a "$OUT/8-apply-twice-$n.log"
done

# 7. Split-policy and grant neuters, applied on top of 001-007 + 009. Each runs ONE suite, stopping at the
#    first named FAIL (the gate's own view). Format: neuter <label> <suite> <sql>
echo "== 7 neuters"
neuter() { # <label> <suite> <sql>
  local db=ev_n log="$OUT/7-neuter-$1.log"
  mkdb "$db" "$SCRATCH/main009" || return
  psql -X -q -v ON_ERROR_STOP=1 -d "$db" -c "$3" >/dev/null 2>"$log.neuter-err" || { echo "neuter failed: $1" | tee -a "$log"; return; }
  { echo "# neuter: $3"; echo "# suite:  $2"; } > "$log"
  local out rc; out="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f "$ROOT/db/tests/$2" 2>&1)"; rc=$?
  { grep -m1 'FAIL' <<< "$out" | sed 's/^psql:[^ ]* //'; echo "psql_exit=$rc passes_before_stop=$(grep -c 'NOTICE:  pass  ' <<< "$out")"; } >> "$log"
  echo "$1: $(tail -2 "$log" | tr '\n' ' ')"
}
# write_split_009: every policy 009 creates, and each grant change it makes
neuter submission_update_using_true       write_split_009_test.sql "alter policy submission_update on submission using (true) with check (true)"
neuter submission_insert_check_true       write_split_009_test.sql "alter policy submission_insert on submission with check (true)"
neuter submission_update_staff_only_off   write_split_009_test.sql "alter policy submission_update_staff_only on submission using (true) with check (true)"
neuter submission_insert_staff_only_off   write_split_009_test.sql "alter policy submission_insert_staff_only on submission with check (true)"
neuter submission_select_widen            write_split_009_test.sql "alter policy submission_select on submission using (tenant_id = app_tenant())"
neuter submdoc_insert_check_true          write_split_009_test.sql "alter policy submission_document_insert on submission_document with check (true)"
neuter submdoc_insert_staff_only_off      write_split_009_test.sql "alter policy submission_document_insert_staff_only on submission_document with check (true)"
neuter submdoc_select_widen               write_split_009_test.sql "alter policy submission_document_select on submission_document using (tenant_id = app_tenant())"
neuter grant_submission_delete            write_split_009_test.sql "grant delete on submission to portico_app"
neuter grant_submission_update_all        write_split_009_test.sql "grant update on submission to portico_app"
neuter grant_submdoc_update_scan_status   write_split_009_test.sql "grant update (scan_status) on submission_document to portico_app"
neuter grant_submdoc_update_all           write_split_009_test.sql "grant update on submission_document to portico_app"
neuter grant_submdoc_delete               write_split_009_test.sql "grant delete on submission_document to portico_app"
neuter grant_business_delete              write_split_009_test.sql "grant delete on business to portico_app"
# control_coverage W7-W10 and W15, through the split-policy shape sme-qa asked for: an ADDITIONAL
# permissive per-command policy, which the single FOR ALL staff_only policy never had to defend against.
neuter cc_W7_update_check_true            control_coverage_test.sql "create policy cc_neuter on auth_token for update using (tenant_id = app_tenant()) with check (true)"
neuter cc_W8_update_staff_any_tenant      control_coverage_test.sql "create policy cc_neuter on upload_intent for update using (app_actor_type() = 'staff') with check (app_actor_type() = 'staff')"
neuter cc_W9_update_business              control_coverage_test.sql "create policy cc_neuter on login_attempt for update using (app_actor_type() = 'business') with check (true)"
neuter cc_W10_update_anyone               control_coverage_test.sql "create policy cc_neuter on app_session for update using (true) with check (true)"
neuter cc_W15_delete_anyone               control_coverage_test.sql "create policy cc_neuter on claim_token for delete using (true)"
neuter cc_W14_grant_delete_docs           control_coverage_test.sql "grant delete on submission_document to portico_app"

echo "== 9 rollback"
# rollback_009_check.sh applies db/migrations/*.sql of the checkout it lives in. For the 008 variant it
# needs W1's migrations, so it runs from a scratch tree holding W1's db/ plus this branch's 009 files.
mkdir -p "$SCRATCH/rb" && cp -R "$SCRATCH/w1/db" "$SCRATCH/rb/" \
  && cp "$ROOT/db/migrations/009_business_write_split.sql" "$SCRATCH/rb/db/migrations/" \
  && mkdir -p "$SCRATCH/rb/db/rollback" "$SCRATCH/rb/db/tests" \
  && cp "$ROOT/db/rollback/009_down.sql" "$SCRATCH/rb/db/rollback/" \
  && cp "$ROOT/db/tests/rollback_009_check.sh" "$ROOT/db/tests/write_split_009_test.sql" "$SCRATCH/rb/db/tests/" \
  && chmod +x "$SCRATCH/rb/db/tests/rollback_009_check.sh"
for pair in "main009:$ROOT/db/tests/rollback_009_check.sh" "w1009:$SCRATCH/rb/db/tests/rollback_009_check.sh"; do
  n="${pair%%:*}"; check="${pair#*:}"
  psql -X -q -d postgres -c "drop database if exists ev_r with (force)" -c "create database ev_r" >/dev/null 2>&1
  "$check" ev_r > "$OUT/9-rollback-$n.log" 2>&1; echo "rollback $n: exit=$?" | tee -a "$OUT/9-rollback-$n.log"
done
# The check must go red against a rollback that does nothing (proves it is not vacuous).
echo "-- no-op rollback" > "$SCRATCH/noop_down.sql"
psql -X -q -d postgres -c "drop database if exists ev_r with (force)" -c "create database ev_r" >/dev/null 2>&1
ROLLBACK_FILE="$SCRATCH/noop_down.sql" "$ROOT/db/tests/rollback_009_check.sh" ev_r > "$OUT/9-rollback-noop-must-fail.log" 2>&1
echo "rollback no-op (must be NON-zero): exit=$?" | tee -a "$OUT/9-rollback-noop-must-fail.log"

psql -X -q -d postgres -c "drop database if exists ev_a with (force)" -c "drop database if exists ev_b with (force)" \
  -c "drop database if exists ev_c with (force)" -c "drop database if exists ev_d with (force)" \
  -c "drop database if exists ev_e with (force)" -c "drop database if exists ev_f with (force)" \
  -c "drop database if exists ev_g with (force)" -c "drop database if exists ev_n with (force)" \
  -c "drop database if exists ev_r with (force)" -c "drop database if exists ev_h with (force)" >/dev/null 2>&1
echo "done; logs in $OUT"
