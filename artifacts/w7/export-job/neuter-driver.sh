#!/usr/bin/env bash
# Hand-neuter driver for db/tests/export_job_test.sql: proves each assertion RED, and records which.
#
# Usage: PGHOST=.. PGPORT=.. PGUSER=postgres PGPASSWORD=.. artifacts/w7/export-job/neuter-driver.sh [out-file]
# Needs a superuser connection to a throwaway PostgreSQL 16 (your own `docker run --rm`).
#
# For each neuter, on a FRESH database built from db/migrations/*.sql:
#   1. apply the neuter (an ALTER or CREATE POLICY on export_job, or RLS switched off);
#   2. run the suite stopping at the first failure (what the mutation gate sees), and print that failure;
#   3. run the suite again WITHOUT stopping, and list EVERY failing assertion tag, because a suite
#      that stops at the first failure cannot show that a later assertion is load-bearing by itself;
#   4. check the assertion the neuter is aimed at is among them: TARGET <tag> HIT or MISS.
# Exit 1 if any neuter leaves the suite green or misses its target. The suite is the oracle; nothing
# here reads pg_policies.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
OUT="${1:-/dev/stdout}"
DB=ej_neuter
MISSES=0

mkfresh() {
  psql -X -q -d postgres -c "drop database if exists $DB with (force)" -c "create database $DB" >/dev/null 2>&1
  for f in "$ROOT"/db/migrations/*.sql; do
    PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$DB" -f "$f" >/dev/null || { echo "migration failed: $f"; return 1; }
  done
}

neuter() { # <label> <target-tag> <sql>
  local label="$1" target="$2" sql="$3" stop all
  mkfresh || return
  psql -X -q -v ON_ERROR_STOP=1 -d "$DB" -c "$sql" >/dev/null 2>&1 || { echo "### $label: NEUTER FAILED TO APPLY"; MISSES=$((MISSES+1)); return; }
  stop="$(psql -X -v ON_ERROR_STOP=1 -d "$DB" -f "$ROOT/db/tests/export_job_test.sql" 2>&1)"
  mkfresh >/dev/null; psql -X -q -v ON_ERROR_STOP=1 -d "$DB" -c "$sql" >/dev/null 2>&1
  all="$(grep -v 'ON_ERROR_STOP on' "$ROOT/db/tests/export_job_test.sql" | psql -X -q -d "$DB" 2>&1)"
  {
    echo "### $label"
    echo "    neuter:  $sql"
    echo "    first:   $(grep -m1 'FAIL' <<< "$stop" | sed 's/^psql:[^ ]* //' | cut -c1-200)"
    echo "    all red: $(grep -o 'FAIL \[[A-Z][0-9]*[^]]*\]' <<< "$all" | sed 's/FAIL //' | sort -u | tr '\n' ' ')"
    if grep -q "FAIL \[$target[] ]" <<< "$all"; then echo "    TARGET $target: HIT"
    else echo "    TARGET $target: MISS"; MISSES=$((MISSES+1)); fi
    if ! grep -q 'FAIL' <<< "$stop"; then echo "    SUITE STAYED GREEN under this neuter"; MISSES=$((MISSES+1)); fi
  } >> "$OUT"
}

P="tenant_id = app_tenant()"
: > "$OUT" 2>/dev/null || true

# --- the gate's own two mutations
neuter "policy using(true)"                         R2  "alter policy staff_only on export_job using (true)"
neuter "RLS off"                                    R2  "alter table export_job no force row level security; alter table export_job disable row level security"
# --- reads
neuter "tenant check dropped"                       R2  "alter policy staff_only on export_job using (app_actor_type() = 'staff')"
neuter "staff check dropped (any actor)"            R6  "alter policy staff_only on export_job using ($P)"
neuter "business admitted"                          R6  "alter policy staff_only on export_job using ($P and app_actor_type() in ('staff','business'))"
neuter "anonymous admitted"                         R9  "alter policy staff_only on export_job using ($P and app_actor_type() in ('staff','none'))"
neuter "staff with no tenant admitted (R10)"        R10 "alter policy staff_only on export_job using (($P or app_tenant() is null) and app_actor_type() = 'staff')"
neuter "empty actor type admitted (R11)"            R11 "alter policy staff_only on export_job using ($P and current_setting('app.actor_type', true) in ('staff',''))"
neuter "actor type compared case-insensitively"     R12 "alter policy staff_only on export_job using ($P and lower(app_actor_type()) = 'staff')"
neuter "unknown actor type admitted (R13)"          R13 "alter policy staff_only on export_job using ($P and app_actor_type() in ('staff','admin'))"
# --- INSERT
neuter "insert check widened to true"               W2  "alter policy staff_only on export_job with check (true)"
neuter "insert check only tenant_id not null (W3)"  W3  "alter policy staff_only on export_job with check (tenant_id is not null)"
neuter "insert check without staff (W4)"            W4  "alter policy staff_only on export_job with check ($P)"
neuter "insert check admitting none (W5)"           W5  "alter policy staff_only on export_job with check ($P and app_actor_type() in ('staff','none'))"
# --- UPDATE / DELETE, through additional or split permissive policies
neuter "extra UPDATE policy, business only (W7)"    W7  "create policy ej_neuter on export_job for update using (app_actor_type() = 'business' and $P) with check (true)"
neuter "extra UPDATE policy, none only (W8)"        W8  "create policy ej_neuter on export_job for update using (app_actor_type() = 'none' and $P) with check (true)"
neuter "split policies, UPDATE with check (true) (W9)" W9 "drop policy staff_only on export_job; create policy ej_s on export_job for select using ($P and app_actor_type() = 'staff'); create policy ej_i on export_job for insert with check ($P and app_actor_type() = 'staff'); create policy ej_u on export_job for update using ($P and app_actor_type() = 'staff') with check (true); create policy ej_d on export_job for delete using ($P and app_actor_type() = 'staff')"
neuter "extra DELETE policy, business only (W10)"   W10 "create policy ej_neuter on export_job for delete using (app_actor_type() = 'business' and $P)"
neuter "extra DELETE policy, none only (W11)"       W11 "create policy ej_neuter on export_job for delete using (app_actor_type() = 'none' and $P)"
neuter "extra UPDATE policy for anyone (W6)"        W6  "create policy ej_neuter on export_job for update using (true) with check (true)"

psql -X -q -d postgres -c "drop database if exists $DB with (force)" >/dev/null 2>&1
echo "neuters not hit or left green: $MISSES" | tee -a "$OUT"
[[ $MISSES -eq 0 ]]
