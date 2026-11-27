#!/usr/bin/env bash
# Hand-neuter driver for db/tests/export_job_test.sql: proves each assertion RED, and records which.
#
# Usage: PGHOST=.. PGPORT=.. PGUSER=postgres PGPASSWORD=.. artifacts/w7/export-job/neuter-driver.sh [out-file]
# Needs a superuser connection to a throwaway PostgreSQL 16 (your own `docker run --rm`).
#
# For each neuter, on a FRESH database built from db/migrations/*.sql:
#   1. apply the neuter (an ALTER or CREATE POLICY on export_job, a trigger, a dropped constraint, or RLS off);
#   2. run the suite stopping at the first failure (what the mutation gate sees) and print that failure;
#   3. run the suite again WITHOUT stopping and list EVERY failing assertion tag;
#   4. check the assertion the neuter is aimed at. Mode "first": the FIRST failure must be that tag
#      (a single-assertion neuter has to isolate it). Mode "any": it only has to be among the failures
#      (used for a neuter that necessarily trips an earlier twin as well, and recorded as such).
# Exit 1 if any neuter leaves the suite green or misses its target. The suite is the oracle; nothing
# here reads pg_policies. The log's header line records the commit under test.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
OUT="${1:-/dev/stdout}"
DB=ej_neuter
MISSES=0

{ echo "# export_job neuter driver | commit $(git -C "$ROOT" rev-parse HEAD) | $(git -C "$ROOT" status --porcelain -- db | wc -l | tr -d ' ') uncommitted db/ changes | $(date -u +%Y-%m-%dT%H:%M:%SZ)"; } > "$OUT"

mkfresh() {
  psql -X -q -d postgres -c "drop database if exists $DB with (force)" -c "create database $DB" >/dev/null 2>&1
  for f in "$ROOT"/db/migrations/*.sql; do
    PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$DB" -f "$f" >/dev/null || { echo "migration failed: $f"; return 1; }
  done
}

neuter() { # <label> <target-tag> <first|any> <sql>
  local label="$1" target="$2" mode="$3" sql="$4" stop all first_tag
  mkfresh || return
  psql -X -q -v ON_ERROR_STOP=1 -d "$DB" -c "$sql" >/dev/null 2>&1 || { echo "### $label: NEUTER FAILED TO APPLY" >> "$OUT"; MISSES=$((MISSES+1)); return; }
  stop="$(psql -X -v ON_ERROR_STOP=1 -d "$DB" -f "$ROOT/db/tests/export_job_test.sql" 2>&1)"
  mkfresh >/dev/null; psql -X -q -v ON_ERROR_STOP=1 -d "$DB" -c "$sql" >/dev/null 2>&1
  all="$(grep -v 'ON_ERROR_STOP on' "$ROOT/db/tests/export_job_test.sql" | psql -X -q -d "$DB" 2>&1)"
  first_tag="$(grep -m1 -o 'FAIL \[[A-Z][0-9]*' <<< "$stop" | sed 's/FAIL \[//')"
  {
    echo "### $label"
    echo "    neuter:  $sql" | tr '\n' ' ' | sed 's/  */ /g'; echo
    echo "    first:   $(grep -m1 'FAIL' <<< "$stop" | sed 's/^psql:[^ ]* //' | cut -c1-200)"
    echo "    all red: $(grep -o 'FAIL \[[A-Z][0-9]*[^]]*\]' <<< "$all" | sed 's/FAIL //' | sort -u | tr '\n' ' ')"
    if [[ "$mode" == first ]]; then
      if [[ "$first_tag" == "$target" ]]; then echo "    TARGET $target (first failure): HIT"
      else echo "    TARGET $target (first failure): MISS, first failure was '$first_tag'"; MISSES=$((MISSES+1)); fi
    else
      if grep -q "FAIL \[$target[] ]" <<< "$all"; then echo "    TARGET $target (among failures; trips '$first_tag' first): HIT"
      else echo "    TARGET $target (among failures): MISS"; MISSES=$((MISSES+1)); fi
    fi
    if ! grep -q -E 'FAIL|ERROR' <<< "$stop"; then echo "    SUITE STAYED GREEN under this neuter"; MISSES=$((MISSES+1)); fi
  } >> "$OUT"
}

P="tenant_id = app_tenant()"
B_ONLY="exists (select 1 from tenant t where t.id = app_tenant() and t.slug like 'ej-ctl-%-b')"

# --- the gate's own two mutations
neuter "policy using(true)"                         R2  first "alter policy staff_only on export_job using (true)"
neuter "RLS off"                                    R2  first "alter table export_job no force row level security; alter table export_job disable row level security"
# --- reads
neuter "tenant check dropped"                       R2  first "alter policy staff_only on export_job using (app_actor_type() = 'staff')"
neuter "staff check dropped (any actor)"            R6  first "alter policy staff_only on export_job using ($P)"
neuter "business admitted"                          R6  first "alter policy staff_only on export_job using ($P and app_actor_type() in ('staff','business'))"
neuter "anonymous admitted"                         R9  first "alter policy staff_only on export_job using ($P and app_actor_type() in ('staff','none'))"
neuter "staff with no tenant admitted"              R10 first "alter policy staff_only on export_job using (($P or app_tenant() is null) and app_actor_type() = 'staff')"
neuter "empty actor type admitted"                  R11 first "alter policy staff_only on export_job using ($P and current_setting('app.actor_type', true) in ('staff',''))"
neuter "actor type compared case-insensitively"     R12 first "alter policy staff_only on export_job using ($P and lower(app_actor_type()) = 'staff')"
neuter "unknown actor type admitted"                R13 first "alter policy staff_only on export_job using ($P and app_actor_type() in ('staff','admin'))"
# --- INSERT
neuter "insert check widened to true"               W2  first "alter policy staff_only on export_job with check (true)"
# The symmetric neuter trips W2 first (staff A inserting for B is the mirror image of W3), so W3 is only 'any'.
neuter "insert check only tenant_id not null (symmetric twin of W2)" W3 any "alter policy staff_only on export_job with check (tenant_id is not null)"
# The asymmetric neuter isolates W3: only a session whose tenant slug ends in -b may write across tenants.
neuter "insert check, tenant B staff may cross tenants (asymmetric, isolates W3)" W3 first "alter policy staff_only on export_job with check (($P or $B_ONLY) and app_actor_type() = 'staff')"
neuter "insert check without staff"                 W4  first "alter policy staff_only on export_job with check ($P)"
neuter "insert check admitting none"                W5  first "alter policy staff_only on export_job with check ($P and app_actor_type() in ('staff','none'))"
# --- UPDATE / DELETE, through additional or split permissive policies
neuter "extra UPDATE policy, business only"         W7  first "create policy ej_neuter on export_job for update using (app_actor_type() = 'business' and $P) with check (true)"
neuter "extra UPDATE policy, none only"             W8  first "create policy ej_neuter on export_job for update using (app_actor_type() = 'none' and $P) with check (true)"
neuter "split policies, UPDATE with check (true)"   W9  first "drop policy staff_only on export_job; create policy ej_s on export_job for select using ($P and app_actor_type() = 'staff'); create policy ej_i on export_job for insert with check ($P and app_actor_type() = 'staff'); create policy ej_u on export_job for update using ($P and app_actor_type() = 'staff') with check (true); create policy ej_d on export_job for delete using ($P and app_actor_type() = 'staff')"
neuter "extra DELETE policy, business only"         W10 first "create policy ej_neuter on export_job for delete using (app_actor_type() = 'business' and $P)"
neuter "extra DELETE policy, none only"             W11 first "create policy ej_neuter on export_job for delete using (app_actor_type() = 'none' and $P)"
neuter "extra UPDATE policy for anyone"             W6  first "create policy ej_neuter on export_job for update using (true) with check (true)"
# --- the documented-behaviour tags: flip each behaviour and the tag must go red (and ONLY that one first)
# Single-quoted: these bodies contain $$-free dollar quoting that bash must not expand.
neuter "TRIGGER refusing a cross-tenant requested_by (what W5 will add)" P2 first 'create function zz_xt() returns trigger language plpgsql security definer set search_path = pg_catalog, public as $fn$ begin if exists (select 1 from staff_user u where u.id = new.requested_by and u.tenant_id <> new.tenant_id and new.tenant_id = app_tenant()) then raise exception $m$cross-tenant requested_by$m$ using errcode = $c$42501$c$; end if; return new; end $fn$; create trigger zz_xt before insert on export_job for each row execute function zz_xt();'
neuter "CHECK on the requester's role (staff_admin only, what W5 will add)" P1 first 'create function zz_role() returns trigger language plpgsql security definer set search_path = pg_catalog, public as $fn$ begin if exists (select 1 from staff_user u where u.id = new.requested_by and u.role <> $r$staff_admin$r$) then raise exception $m$requester is not staff_admin$m$ using errcode = $c$42501$c$; end if; return new; end $fn$; create trigger zz_role before insert on export_job for each row execute function zz_role();'
neuter "FOREIGN KEY on requested_by dropped"        P3  first "alter table export_job drop constraint export_job_requested_by_fkey"

psql -X -q -d postgres -c "drop database if exists $DB with (force)" >/dev/null 2>&1
echo "neuters not hit or left green: $MISSES" | tee -a "$OUT"
[[ $MISSES -eq 0 ]]
