#!/usr/bin/env bash
# Body mutants for migration 012 (W5.1 round 1, blocker 6). The mutation gate mutates owners, policies and RLS; it proves nothing about
# what a definer function's BODY does. Each mutant below neuters one rule in 012's own text, builds a database from the mutated file, and
# must be caught by the export suite or by the legacy/concurrency check. A mutant that nothing catches is a rule nobody tests.
#
#   db/tests/export_012_mutants.sh <database-name-prefix> <output-dir>
# Connection comes from the standard PG* env vars; superuser required. Writes one .patch per mutant into <output-dir>; those are the
# committed record of exactly what was changed.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: export_012_mutants.sh <database-name-prefix> <output-dir>}"
OUT="${2:?usage: export_012_mutants.sh <database-name-prefix> <output-dir>}"
mkdir -p "$OUT"
ORIG=db/migrations/012_export.sql
fail() { echo "EXPORT 012 MUTANTS FAILED: $*" >&2; exit 1; }

# name ^ what it neuters ^ text to find in 012 ^ replacement ^ which occurrence (a number, or "all"; default 1)
# The delimiter is ^ because the SQL itself contains | and ||.
mutants=(
  "role-gate-weaker^BOTH functions let a reviewer through (in ('staff_admin','staff_reviewer'))^v_role <> 'staff_admin'^v_role not in ('staff_admin', 'staff_reviewer')^all"
  "window-interval^the one-hour download window becomes ten years^interval '1 hour'^interval '10 years'"
  "audit-download^the export.downloaded audit row goes to a different action name^'export.downloaded'^'export.zzz'"
  "audit-requested^the export.requested audit row goes to a different action name^'export.requested'^'export.zzz'"
  "audit-reuse^the repeated-request audit row goes to a different action name^'export.request_reused'^'export.zzz'"
  "prefix-check^the key-prefix rule is removed^and j.storage_key like 'exports/' || p_tenant::text || '/%'^"
  "future-completed^the completed_at <= now() rule is removed^and j.completed_at <= now()\\n  for update;^\\n  for update;"
  "abandoned-rule^the 15 minute grace becomes 15 years^interval '15 minutes'^interval '15 years'"
  "lease-rule^an expired lease no longer abandons a running job^coalesce(j.lease_until, j.created_at + c_abandon_after) < now()^false"
  "unique-index^the partial unique index becomes a plain index^create unique index if not exists export_job_one_open_full_csv^create index if not exists export_job_one_open_full_csv"
  "tenant-check-request^the tenant assertion is removed from export_request^perform assert_session_tenant(p_tenant);\\n\\n  -- The requester^-- The requester"
  "tenant-check-download^the tenant assertion is removed from export_download_open^perform assert_session_tenant(p_tenant);^-- (removed)^2"
  "legacy-cleanup^the one-time legacy cleanup does nothing^where storage_key is not null or status in ('queued', 'running', 'complete')^where false"
  "rate-cap^the request cap never refuses^if v_made >= greatest(coalesce(p_max_per_24h, 3), 1) then^if false then"
  "open-cap^the open cap never refuses^if v_job.opens >= greatest(coalesce(p_max_opens, 5), 1) then^if false then"
  "open-count^an open is not counted^set opens = j.opens + 1^set opens = j.opens"
  "row-lock^the job row is no longer locked while opens are counted^\\n  for update;^;"
)

killed=0; survived=0; n=0
for m in "${mutants[@]}"; do
  IFS='^' read -r name what old new which <<< "$m"
  which="${which:-1}"
  n=$((n + 1))
  work="$(mktemp -d)"; cp db/migrations/*.sql "$work/"
  python3 -I - "$work/012_export.sql" "$old" "$new" "$which" <<'PY' || fail "$name: the text to mutate is not in 012 (the mutant no longer applies)"
import sys
p, old, new, which = sys.argv[1], sys.argv[2].replace('\\n', '\n'), sys.argv[3].replace('\\n', '\n'), sys.argv[4]
s = open(p).read()
if old not in s:
    sys.exit(1)
if which == 'all':
    s = s.replace(old, new)
else:
    n = int(which)
    parts = s.split(old)
    if len(parts) <= n:
        sys.exit(1)
    s = old.join(parts[:n]) + new + old.join(parts[n:])
open(p, 'w').write(s)
PY
  diff -u "$ORIG" "$work/012_export.sql" > "$OUT/$(printf '%02d' "$n")-$name.patch" || true

  db="${PREFIX}_m$n"
  psql -X -q -c "create database $db" postgres || fail "could not create $db"
  caught=""
  built=1
  for f in "$work"/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$db" -f "$f" >/dev/null 2>&1 || { built=0; break; }; done
  if [[ $built -eq 0 ]]; then
    caught="the mutated chain does not even build (counts as caught, but the mutant is not a useful one)"
  else
    out="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f db/tests/export_job_test.sql 2>&1)"; rc=$?
    if [[ $rc -ne 0 ]]; then caught="the suite: $(grep -m1 -oE 'FAIL \[[A-Za-z0-9]+\]' <<< "$out" || grep -m1 -oE 'ERROR:.*' <<< "$out" | cut -c1-90)"; fi
  fi
  if [[ -z "$caught" ]]; then
    cdb="${PREFIX}_c$n"; psql -X -q -c "create database $cdb" postgres
    cout="$(MIGRATIONS_DIR="$work" db/tests/export_legacy_and_concurrency_check.sh "$cdb" 2>&1)" || caught="the legacy/concurrency check: $( (grep -m1 'FAILED' <<< "$cout" || tail -n 1 <<< "$cout") | cut -c1-170)"
    psql -X -q -c "drop database if exists $cdb" postgres
  fi
  psql -X -q -c "drop database if exists $db" postgres
  if [[ -n "$caught" ]]; then killed=$((killed + 1)); echo "KILLED   $name ($what): $caught"
  else survived=$((survived + 1)); echo "SURVIVED $name ($what)"; fi
done
echo "export_012_mutants: $n mutants, $killed killed, $survived survived"
[[ $survived -eq 0 ]]
