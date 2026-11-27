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

# name ^ what it neuters ^ text to find in 012 ^ replacement   (the delimiter is ^ because the SQL itself contains | and ||)
mutants=(
  "role-literal^the staff_admin gate becomes staff_reviewer^'staff_admin'^'staff_reviewer'"
  "window-interval^the one-hour download window becomes ten years^interval '1 hour'^interval '10 years'"
  "audit-download^the export.downloaded audit row goes to a different action name^'export.downloaded'^'export.zzz'"
  "audit-reuse^the repeated-request audit row goes to a different action name^'export.request_reused'^'export.zzz'"
  "prefix-check^the key-prefix rule is removed^and j.storage_key like 'exports/' || p_tenant::text || '/%'^"
  "future-completed^the completed_at <= now() rule is removed^and j.completed_at <= now();^;"
  "abandoned-rule^the 15 minute grace becomes 15 years^interval '15 minutes'^interval '15 years'"
  "unique-index^the partial unique index becomes a plain index^create unique index if not exists export_job_one_open_full_csv^create index if not exists export_job_one_open_full_csv"
  "tenant-check^the tenant assertion is removed from export_request^perform assert_session_tenant(p_tenant);\\n\\n  -- The requester^-- The requester"
)

killed=0; survived=0; n=0
for m in "${mutants[@]}"; do
  IFS='^' read -r name what old new <<< "$m"
  n=$((n + 1))
  work="$(mktemp -d)"; cp db/migrations/*.sql "$work/"
  python3 -I - "$work/012_export.sql" "$old" "$new" <<'PY' || fail "$name: the text to mutate is not in 012 (the mutant no longer applies)"
import sys
p, old, new = sys.argv[1], sys.argv[2].replace('\\n', '\n'), sys.argv[3].replace('\\n', '\n')
s = open(p).read()
if old not in s:
    sys.exit(1)
open(p, 'w').write(s.replace(old, new, 1))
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
    if [[ $rc -ne 0 ]]; then caught="the suite: $(grep -m1 -oE 'FAIL \[[A-Za-z0-9]+\]' <<< "$out")"; fi
  fi
  if [[ -z "$caught" ]]; then
    cdb="${PREFIX}_c$n"; psql -X -q -c "create database $cdb" postgres
    if ! MIGRATIONS_DIR="$work" db/tests/export_legacy_and_concurrency_check.sh "$cdb" >/dev/null 2>&1; then caught="the legacy/concurrency check"; fi
    psql -X -q -c "drop database if exists $cdb" postgres
  fi
  psql -X -q -c "drop database if exists $db" postgres
  if [[ -n "$caught" ]]; then killed=$((killed + 1)); echo "KILLED   $name ($what): $caught"
  else survived=$((survived + 1)); echo "SURVIVED $name ($what)"; fi
done
echo "export_012_mutants: $n mutants, $killed killed, $survived survived"
[[ $survived -eq 0 ]]
