#!/usr/bin/env bash
# Body mutants for migration 012. The mutation gate mutates owners, policies and RLS; it proves nothing about what a definer function's BODY
# does. Each mutant below neuters one rule in 012's own text, builds a database from the mutated file, and must be KILLED BY THE ASSERTION
# NAMED FOR IT: a failure of a different assertion, a mutated chain that does not even build, or a mutant nothing catches all count as NOT killed
# (a mutant that dies of a crash proves nothing about the rule it neutered).
#
#   db/tests/export_012_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]
# Connection comes from the standard PG* env vars; superuser required. Writes one .patch per mutant into <output-dir>; those are the
# committed record of exactly what was changed. With names, only those mutants run (the unique-index red evidence uses `unique-index`).
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: export_012_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]}"
OUT="${2:?usage: export_012_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]}"
shift 2
want=("$@")
mkdir -p "$OUT"
ORIG=db/migrations/012_export.sql
fail() { echo "EXPORT 012 MUTANTS FAILED: $*" >&2; exit 1; }

# name ^ what it neuters ^ text to find in 012 ^ replacement ^ which occurrence (a number, or "all") ^ THE NAMED KILLER (a text the failure must contain)
# The delimiter is ^ because the SQL itself contains | and ||. Several edits to one mutant are joined with @@ in both the find and the replacement.
ABANDON='  -- A stuck job never blocks the tenant: queued for too long, or running with a lease that has run out, is abandoned.\n  update export_job j set status = '"'"'failed'"'"', failure_code = '"'"'abandoned'"'"'\n  where j.tenant_id = p_tenant and j.scope = '"'"'full'"'"' and j.format = '"'"'csv'"'"'\n    and ((j.status = '"'"'queued'"'"'  and j.created_at < now() - c_abandon_after)\n      or (j.status = '"'"'running'"'"' and coalesce(j.lease_until, j.created_at + c_abandon_after) < now()));\n\n'
mutants=(
  "role-gate-request^export_request lets a reviewer through^v_role <> 'staff_admin'^v_role not in ('staff_admin', 'staff_reviewer')^1^FAIL [X4]"
  "role-gate-download^export_download_open lets a reviewer through^v_role <> 'staff_admin'^v_role not in ('staff_admin', 'staff_reviewer')^2^FAIL [D8]"
  "window-interval^the one-hour download window becomes ten years^interval '1 hour'^interval '10 years'^1^FAIL [D3]"
  "window-24h^the 24 hour request window becomes ten days^j.created_at > now() - interval '24 hours'^j.created_at > now() - interval '240 hours'^1^FAIL [X21]"
  "audit-download^the export.downloaded audit row goes to a different action name^'export.downloaded'^'export.zzz'^1^FAIL [A4]"
  "audit-requested^the export.requested audit row goes to a different action name^'export.requested'^'export.zzz'^1^FAIL [A1]"
  "audit-reuse^the repeated-request audit row goes to a different action name^'export.request_reused'^'export.zzz'^1^FAIL [A7]"
  "prefix-check^the key-prefix rule is removed^and j.storage_key like 'exports/' || p_tenant::text || '/%'^^1^FAIL [D4c]"
  "future-completed^the completed_at <= now() rule is removed^and j.completed_at <= now()\\n  for update;^\\n  for update;^1^FAIL [D4b]"
  "abandoned-rule^the 15 minute grace becomes 15 years^interval '15 minutes'^interval '15 years'^1^FAIL [X11]"
  "lease-rule^an expired lease no longer abandons a running job^coalesce(j.lease_until, j.created_at + c_abandon_after) < now()^false^1^FAIL [X14]"
  "abandon-after-open-select^the abandon rule runs AFTER the open job is read, so a stale job is returned as open instead of replaced^${ABANDON}@@  order by j.created_at limit 1;\\n\\n  if v_id is null then^@@  order by j.created_at limit 1;\\n\\n${ABANDON}  if v_id is null then^1^FAIL [X11]"
  "unique-index^the partial unique index becomes a plain index^create unique index if not exists export_job_one_open_full_csv^create index if not exists export_job_one_open_full_csv^1^FAIL [K4]"
  "tenant-check-request^the tenant assertion is removed from export_request^perform assert_session_tenant(p_tenant);\\n\\n  -- The requester^-- The requester^1^FAIL [X9]"
  "tenant-check-download^the tenant assertion is removed from export_download_open^perform assert_session_tenant(p_tenant);^-- (removed)^2^FAIL [D11]"
  "legacy-cleanup^the one-time legacy cleanup does nothing^where storage_key is not null or status in ('queued', 'running', 'complete')^where false^1^a legacy row is still open, complete or keyed after 012"
  "rate-cap^the request cap never refuses (neither before the insert nor in the recount after it that 013 added: with both walls down the cap is gone)^if v_made >= least(greatest(coalesce(p_max_per_24h, 3), 1), 20) then@@if v_made > least(greatest(coalesce(p_max_per_24h, 3), 1), 20) then^if false then@@if false then^1^FAIL [X16]"
  "open-cap^the open cap never refuses^if v_job.opens >= least(greatest(coalesce(p_max_opens, 5), 1), 50) then^if false then^1^FAIL [D13c]"
  "ceiling-request^the database's own ceiling of 20 new exports is removed (everywhere it is applied: the check, the wait and the recount after the insert)^least(greatest(coalesce(p_max_per_24h, 3), 1), 20)^greatest(coalesce(p_max_per_24h, 3), 1)^all^FAIL [X19b]"
  "ceiling-open^the database's own ceiling of 50 opens is removed^least(greatest(coalesce(p_max_opens, 5), 1), 50)^greatest(coalesce(p_max_opens, 5), 1)^1^FAIL [D15b]"
  "retry-after-oldest^Retry-After counts from the OLDEST job, not the (made - cap + 1)th^offset greatest(v_made - least(greatest(coalesce(p_max_per_24h, 3), 1), 20), 0)^offset 0^1^FAIL [X20]"
  "retry-after-hint-dropped^the seconds are no longer in HINT (a .NET client then falls back to a fixed wait)^detail = v_wait, hint = v_wait;^detail = v_wait;^1^FAIL [X20b]"
  "open-count^an open is not counted^set opens = j.opens + 1^set opens = j.opens^1^FAIL [D13c]"
  "row-lock^the job row is no longer locked while opens are counted^\\n  for update;^;^1^three opens with 4 already recorded and a cap of 5 gave 3 success"
  "round1-overloads-kept^the round 1 overloads are not dropped before the creates^drop function if exists export_request(uuid, text, text);^select 1;^1^a round 1 overload of an export function survived 012"
)

n=0; killed=0; survived=0
for m in "${mutants[@]}"; do
  IFS='^' read -r name what old new which killer <<< "$m"
  which="${which:-1}"
  n=$((n + 1))
  if [[ ${#want[@]} -gt 0 && ! " ${want[*]} " == *" $name "* ]]; then continue; fi
  work="$(mktemp -d)"; cp db/migrations/*.sql "$work/"
  python3 -I - "$work/012_export.sql" "$old" "$new" "$which" <<'PY' || fail "$name: the text to mutate is not in 012 (the mutant no longer applies)"
import sys
p, olds, news, which = sys.argv[1], sys.argv[2].split('@@'), sys.argv[3].split('@@'), sys.argv[4]
s = open(p).read()
if len(olds) != len(news):
    sys.exit(1)
for old, new in zip(olds, news):
    old, new = old.replace('\\n', '\n'), new.replace('\\n', '\n')
    if old not in s:
        sys.exit(1)
    if which == 'all':
        s = s.replace(old, new)
    else:
        k = int(which)
        parts = s.split(old)
        if len(parts) <= k:
            sys.exit(1)
        s = old.join(parts[:k]) + new + old.join(parts[k:])
open(p, 'w').write(s)
PY
  diff -u "$ORIG" "$work/012_export.sql" > "$OUT/$(printf '%02d' "$n")-$name.patch" || true

  db="${PREFIX}_m$n"
  psql -X -q -c "create database $db" postgres || fail "could not create $db"
  caught=""
  built=1
  for f in "$work"/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$db" -f "$f" >/dev/null 2>&1 || { built=0; break; }; done
  if [[ $built -eq 0 ]]; then
    caught="the mutated chain does not even build"
  else
    out="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f db/tests/export_job_test.sql 2>&1)"; rc=$?
    if [[ $rc -ne 0 ]]; then caught="the suite: $(grep -m1 -oE 'FAIL \[[A-Za-z0-9]+\]' <<< "$out" || grep -m1 -oE 'ERROR:.*' <<< "$out" | cut -c1-90)"; fi
  fi
  if [[ -z "$caught" ]]; then
    cdb="${PREFIX}_c$n"; psql -X -q -c "create database $cdb" postgres
    cout="$(MIGRATIONS_DIR="$work" db/tests/export_legacy_and_concurrency_check.sh "$cdb" 2>&1)" || caught="the legacy/concurrency check: $( (grep -m1 'FAILED' <<< "$cout" || tail -n 1 <<< "$cout") | cut -c1-200)"
    psql -X -q -c "drop database if exists $cdb" postgres
    psql -X -q -c "drop database if exists ${cdb}_multi" postgres
  fi
  psql -X -q -c "drop database if exists $db" postgres
  if [[ -z "$caught" ]]; then
    survived=$((survived + 1)); echo "SURVIVED $name ($what)"
  elif [[ -n "$killer" && "$caught" == *"$killer"* ]]; then
    killed=$((killed + 1)); echo "KILLED   $name ($what): $caught"
  else
    survived=$((survived + 1)); echo "NOT KILLED BY ITS NAMED ASSERTION  $name ($what): caught as [$caught], the named killer is [${killer:-<none named>}]"
  fi
done
echo "export_012_mutants: $((killed + survived)) mutants, $killed killed by their named assertion, $survived not"
[[ $survived -eq 0 ]]
