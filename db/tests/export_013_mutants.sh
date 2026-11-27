#!/usr/bin/env bash
# Body mutants for migration 013 (the export worker), and for the two other files that carry its walls (990, and 012's cap recount). The mutation gate mutates owners, policies and
# RLS; it proves nothing about what a definer function's BODY does. Each mutant below neuters ONE rule, builds a database from the mutated chain, and must be KILLED BY THE ASSERTION
# NAMED FOR IT: a failure of a different assertion, a mutated chain that does not even build, or a mutant nothing catches all count as NOT killed (a mutant that dies of a crash
# proves nothing about the rule it neutered). A killer written FAIL [X] is an assertion of db/tests/export_worker_013_test.sql; one written CHECK:text is a failure of
# db/tests/export_worker_013_check.sh (two sessions) whose message contains the text, run only when the suite is green on the mutant.
#
#   db/tests/export_013_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]
# Connection comes from the standard PG* env vars; superuser required. One .patch per mutant goes into <output-dir>: the committed record of exactly what was changed.
# A mutant whose killer is EQUIVALENT(...) is expected to SURVIVE, and the reason is the text in the parentheses; it is reported, never counted as a failure.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: export_013_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]}"
OUT="${2:?usage: export_013_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]}"
shift 2
want=("$@")
mkdir -p "$OUT"
fail() { echo "EXPORT 013 MUTANTS FAILED: $*" >&2; exit 1; }

# name ^ what it neuters ^ file ^ text to find ^ replacement ^ which occurrence (a number) ^ THE NAMED KILLER
# The delimiter is ^ because the SQL itself contains | and ||. Several edits to one mutant are joined with @@ in both the find and the replacement. \n in a text is a newline.
mutants=(
  "execute-to-app^an EXECUTE on export_claim is granted to portico_app (the request path could claim jobs)^990_role_grants.sql^['portico_scanner', 'export_claim(uuid,integer)'],^['portico_scanner', 'export_claim(uuid,integer)'],\n    ['portico_app', 'export_claim(uuid,integer)'],^1^FAIL [E2]"
  "execute-pages-to-app^an EXECUTE on export_businesses_page is granted to portico_app (the request path could read a tenant's whole book)^990_role_grants.sql^['portico_scanner', 'export_businesses_page(uuid,uuid,integer,uuid,integer)'],^['portico_scanner', 'export_businesses_page(uuid,uuid,integer,uuid,integer)'],\n    ['portico_app', 'export_businesses_page(uuid,uuid,integer,uuid,integer)'],^1^FAIL [E2]"
  "scanner-only-removed-claim^export_claim no longer checks that the login is portico_scanner^013_export_worker.sql^if not pg_has_role(session_user, 'portico_scanner', 'member') then^if false then^2^FAIL [E10]"
  "tenant-filter-pages^the tenant filter is dropped from the businesses page AND the definer's business policy admits every tenant (the second wall gone with the first)^013_export_worker.sql^where b.tenant_id = p_tenant and b.id > coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid)@@\ncommit;^where b.id > coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid)@@\nalter policy definer_select on business using (true);\n\ncommit;^1^FAIL [T1]"
  "tenant-filter-pages-rls-only^the tenant filter is dropped from the businesses page but RLS (the second wall) still holds^013_export_worker.sql^where b.tenant_id = p_tenant and b.id > coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid)^where b.id > coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid)^1^EQUIVALENT(row-level security still scopes the read: no single wall of a doubly walled read can be seen from outside)"
  "tenant-check-claim^export_claim no longer asserts the session tenant^013_export_worker.sql^perform assert_session_tenant(p_tenant);\n\n  loop^loop^1^FAIL [C6]"
  "tenant-check-pages^export_businesses_page no longer asserts the session tenant^013_export_worker.sql^perform assert_session_tenant(p_tenant);^-- (removed)^3^FAIL [T5]"
  "lease-ignored^export_claim ignores the lease: a running job with a LIVE lease is claimable^013_export_worker.sql^and (j.status = 'queued' or (j.status = 'running' and coalesce(j.lease_until, j.created_at) < now()))\n    order by j.created_at, j.id^and j.status in ('queued', 'running')\n    order by j.created_at, j.id^1^FAIL [C5]"
  "lease-bounds-removed^the database's own bounds on a requested lease (10 s to 15 min) are removed^013_export_worker.sql^v_lease  integer := least(greatest(coalesce(p_lease_seconds, 120), 10), 900);^v_lease  integer := coalesce(p_lease_seconds, 120);^1^FAIL [C9]"
  "attempts-limit^a job may be claimed a thousand times, not three^013_export_worker.sql^c_max_attempts constant integer := 3;^c_max_attempts constant integer := 1000;^1^FAIL [C12]"
  "skip-locked-removed^export_claim waits for a locked row instead of skipping it^013_export_worker.sql^limit 1\n    for update skip locked;^limit 1\n    for update;^1^CHECK:WAITED"
  "page-lease-not-live^a page read no longer needs a LIVE lease (a worker that stopped renewing keeps reading)^013_export_worker.sql^and j.attempts = p_attempt and j.lease_until > now()) then^and j.attempts = p_attempt) then^1^FAIL [F4]"
  "fence-removed-complete^export_complete no longer compares the attempt: a stale worker can complete a re-claimed job^013_export_worker.sql^if v_job.status <> 'running' or v_job.attempts <> p_attempt then\n    raise exception 'export_lease_lost' using errcode = '22023';\n  end if;\n\n  update export_job j\n     set status = 'complete'^if v_job.status <> 'running' then\n    raise exception 'export_lease_lost' using errcode = '22023';\n  end if;\n\n  update export_job j\n     set status = 'complete'^1^FAIL [D5]"
  "complete-key-not-derived^export_complete accepts any key the worker names^013_export_worker.sql^if p_storage_key is distinct from^if false and p_storage_key is distinct from^1^FAIL [D1]"
  "complete-not-idempotent^a completion repeated is no longer answered already_complete^013_export_worker.sql^if v_job.status = 'complete' and v_job.storage_key = p_storage_key and v_job.attempts = p_attempt then^if false then^1^FAIL [D9]"
  "audit-completed-renamed^the export.completed audit row goes to a different action name^013_export_worker.sql^'export.completed'^'export.zzz'^1^FAIL [D10]"
  "fail-code-open^export_fail accepts any failure code, the database's own words included^013_export_worker.sql^if p_code is null or p_code not in ('storage_error', 'source_error', 'internal') then^if p_code is null then^1^FAIL [X2]"
  "definer-update-widened^the definer may UPDATE tenant_id of an export_job^013_export_worker.sql^grant update (storage_key, row_count, completed_at, lease_until, attempts) on export_job to portico_definer;^grant update (storage_key, row_count, completed_at, lease_until, attempts, tenant_id) on export_job to portico_definer;^1^FAIL [G3]"
  "policy-using-true^the definer's SELECT policy on export_job admits every tenant^013_export_worker.sql^create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant());^create policy definer_select on export_job for select to portico_definer using (true);^1^FAIL [P1]"
  "policy-any-actor^the definer's SELECT policy on export_job no longer requires the worker (no actor): a session with a business actor reads jobs through it^013_export_worker.sql^create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant() and app_actor_type() = 'none');^create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant());^1^FAIL [P7]"
  "storage-key-check-removed^the table no longer binds a worker-run row's storage_key to exports/<tenant>/<id>.zip^013_export_worker.sql^check (storage_key is null or attempts = 0 or storage_key = 'exports/' || tenant_id::text || '/' || id::text || '.zip') not valid;^check (true) not valid;^1^FAIL [D17]"
  "page-index-removed^business (tenant_id, id) is not created: every page sorts the tenant's whole book^013_export_worker.sql^create index if not exists business_tenant_id_idx on business (tenant_id, id);^select 1;^1^FAIL [N1]"
  "isolation-check-removed^export_request accepts a repeatable-read transaction^012_export.sql^if current_setting('transaction_isolation') <> 'read committed' then^if false then^1^FAIL [I1]"
  "cap-counts-system-failures^the cap counts exports that failed for the system's reasons again, so three storage errors lock a tenant out^012_export.sql^ and (j.failure_code is null or j.failure_code = 'legacy')^^all^FAIL [L2b]"
  "recount-removed^export_request no longer counts the cap again after its insert (the residual window of 012 header 7b reopens)^012_export.sql^    if v_inserted then\n      select count(*) into v_made^    if false then\n      select count(*) into v_made^1^CHECK:THE CAP OF 1 WAS EXCEEDED"
)

n=0; killed=0; survived=0; equivalent=0
for m in "${mutants[@]}"; do
  IFS='^' read -r name what file old new which killer <<< "$m"
  n=$((n + 1))
  if [[ ${#want[@]} -gt 0 && ! " ${want[*]} " == *" $name "* ]]; then continue; fi
  work="$(mktemp -d)"; cp db/migrations/*.sql "$work/"
  python3 -I - "$work/$file" "$old" "$new" "$which" <<'PY' || fail "$name: the text to mutate is not in $file (the mutant no longer applies)"
import sys
p, olds, news, which = sys.argv[1], sys.argv[2].split('@@'), sys.argv[3].split('@@'), sys.argv[4]
all_of_them = which == 'all'
which = 1 if all_of_them else int(which)
s = open(p).read()
if len(olds) != len(news):
    sys.exit(1)
for old, new in zip(olds, news):
    old, new = old.replace('\\n', '\n'), new.replace('\\n', '\n')
    parts = s.split(old)
    if len(parts) <= which:
        sys.exit(1)
    s = new.join(parts) if all_of_them else old.join(parts[:which]) + new + old.join(parts[which:])
open(p, 'w').write(s)
PY
  diff -u "db/migrations/$file" "$work/$file" > "$OUT/$(printf '%02d' "$n")-$name.patch" || true

  db="${PREFIX}_m$n"
  psql -X -q -c "create database $db" postgres || fail "could not create $db"
  caught=""
  built=1
  for f in "$work"/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$db" -f "$f" >/dev/null 2>&1 || { built=0; break; }; done
  if [[ $built -eq 0 ]]; then
    caught="the mutated chain does not even build"
  else
    out="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f db/tests/export_worker_013_test.sql 2>&1)"; rc=$?
    if [[ $rc -ne 0 ]]; then caught="the suite: $(grep -m1 -oE 'FAIL \[[A-Za-z0-9]+\]' <<< "$out" || grep -m1 -oE 'ERROR:.*' <<< "$out" | cut -c1-90)"; fi
  fi
  if [[ -z "$caught" ]]; then
    cdb="${PREFIX}_c$n"; psql -X -q -c "create database $cdb" postgres
    cout="$(MIGRATIONS_DIR="$work" db/tests/export_worker_013_check.sh "$cdb" 2>&1)" || caught="the two-session check: $( (grep -m1 'FAILED' <<< "$cout" || tail -n 1 <<< "$cout") | cut -c1-200)"
  fi
  if [[ -z "$caught" ]]; then
    if [[ "$killer" == EQUIVALENT* ]]; then equivalent=$((equivalent + 1)); echo "EQUIVALENT $name ($what): survived as expected: ${killer#EQUIVALENT}"
    else survived=$((survived + 1)); echo "SURVIVED $name ($what)"; fi
  elif [[ "$killer" == CHECK:* && "$caught" == "the two-session check:"*"${killer#CHECK:}"* ]]; then
    killed=$((killed + 1)); echo "KILLED   $name ($what): $caught"
  elif [[ "$killer" == "FAIL ["* && "$caught" == "the suite: $killer" ]]; then
    killed=$((killed + 1)); echo "KILLED   $name ($what): $caught"
  elif [[ "$killer" == EQUIVALENT* ]]; then
    survived=$((survived + 1)); echo "NOT EQUIVALENT $name ($what): it was killed ($caught) though declared equivalent"
  else
    survived=$((survived + 1)); echo "NOT KILLED BY ITS NAMED ASSERTION  $name ($what): caught as [$caught], the named killer is [$killer]"
  fi
done
echo "export_013_mutants: $((killed + survived + equivalent)) mutants, $killed killed by their named assertion, $equivalent equivalent (expected to survive), $survived not"
[[ $survived -eq 0 ]]
