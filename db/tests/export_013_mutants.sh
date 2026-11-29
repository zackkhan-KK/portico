#!/usr/bin/env bash
# Body mutants for migration 013 (the export worker), and for the two other files that carry its walls (990, and 012's cap recount). The mutation gate mutates owners, policies and
# RLS; it proves nothing about what a definer function's BODY does. Each mutant below neuters ONE rule, builds a database from the mutated chain, and must be KILLED BY THE ASSERTION
# NAMED FOR IT: a failure of a different assertion, a mutated chain that does not even build, or a mutant nothing catches all count as NOT killed (a mutant that dies of a crash
# proves nothing about the rule it neutered). A killer written FAIL [X] is an assertion of db/tests/export_worker_013_test.sql; one written CHECK:text is a failure of
# db/tests/export_worker_013_check.sh (two sessions) whose message contains the text, run only when the suite is green on the mutant.
#
#   db/tests/export_013_mutants.sh <database-name-prefix> <output-dir> [<mutant name> ...]
# Connection comes from the standard PG* env vars; superuser required. One .patch per mutant goes into <output-dir>: the committed record of exactly what was changed.
# W5.3: a killer written R:FAIL [x] is an assertion of db/tests/export_retention_013_test.sql (the retention suite), run only when the worker suite is green on the mutant.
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
  "tenant-filter-pages^the tenant filter is dropped from the businesses page AND the definer's business policy admits every tenant (the second wall gone with the first)^013_export_worker.sql^where b.tenant_id = p_tenant and b.id > p_after@@\ncommit;^where b.id > p_after@@\nalter policy definer_select on business using (true);\n\ncommit;^1^FAIL [T1]"
  "tenant-filter-pages-rls-only^the tenant filter is dropped from the businesses page but RLS (the second wall) still holds^013_export_worker.sql^where b.tenant_id = p_tenant and b.id > p_after^where b.id > p_after^1^EQUIVALENT(row-level security still scopes the read: no single wall of a doubly walled read can be seen from outside)"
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
  "definer-update-widened^the definer may UPDATE tenant_id of an export_job^013_export_worker.sql^grant update (storage_key, row_count, completed_at, lease_until, attempts, purged_at) on export_job to portico_definer;^grant update (storage_key, row_count, completed_at, lease_until, attempts, purged_at, tenant_id) on export_job to portico_definer;^1^FAIL [G3]"
  "policy-using-true^the definer's SELECT policy on export_job admits every tenant^013_export_worker.sql^create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant() and app_actor_type() = 'none');^create policy definer_select on export_job for select to portico_definer using (true);^1^FAIL [P1]"
  "policy-any-actor^the definer's SELECT policy on export_job no longer requires the worker (no actor): a session with a business actor reads jobs through it^013_export_worker.sql^create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant() and app_actor_type() = 'none');^create policy definer_select on export_job for select to portico_definer using (tenant_id = app_tenant());^1^FAIL [P7]"
  "storage-key-check-removed^the table no longer binds a worker-run row's storage_key to exports/<tenant>/<id>.zip^013_export_worker.sql^check (storage_key is null or attempts = 0 or storage_key = 'exports/' || tenant_id::text || '/' || id::text || '.zip') not valid;^check (true) not valid;^1^FAIL [D17]"
  "page-index-removed^business (tenant_id, id) is not created: every page sorts the tenant's whole book^013_export_worker.sql^create index if not exists business_tenant_id_idx on business (tenant_id, id);^select 1;^1^FAIL [N1]"
  "isolation-check-removed^export_request accepts a repeatable-read transaction^012_export.sql^if current_setting('transaction_isolation') <> 'read committed' then^if false then^1^FAIL [I1]"
  "cap-counts-system-failures^the cap counts exports that failed for the system's reasons again, so three storage errors lock a tenant out^012_export.sql^ and (j.failure_code is null or j.failure_code = 'legacy' or (j.failure_code = 'abandoned' and j.attempts = 0))^^all^FAIL [L2b]"
  "recount-removed^export_request no longer counts the cap again after its insert (the residual window of 012 header 7b reopens)^012_export.sql^    if v_inserted then\n      select count(*) into v_made^    if false then\n      select count(*) into v_made^1^CHECK:THE CAP OF 1 WAS EXCEEDED"
  # ---- the W5.2 approval's extra items (worker suite killers) ----
  "submission-index-removed^submission (tenant_id, id) is not created: every submissions page sorts the tenant's whole book^013_export_worker.sql^create index if not exists submission_tenant_id_idx on submission (tenant_id, id);^select 1;^1^FAIL [N1]"
  "page-cursor-coalesce-businesses^the businesses page compares the cursor through coalesce again (a cached plan filters instead of range-scanning)^013_export_worker.sql^where b.tenant_id = p_tenant and b.id > p_after^where b.tenant_id = p_tenant and b.id > coalesce(p_after, '00000000-0000-0000-0000-000000000000'::uuid)^1^FAIL [N2]"
  "page-cursor-null-or-submissions^the submissions page compares the cursor as (p_after is null or ...) again^013_export_worker.sql^where s.tenant_id = p_tenant and s.id > p_after^where s.tenant_id = p_tenant and (p_after is null or s.id > p_after)^1^FAIL [N2]"
  "abandoned-claimed-counted^an export abandoned AFTER a worker claimed it counts toward the cap again (the lapsed lease of a crashed worker eats a request)^012_export.sql^(j.failure_code is null or j.failure_code = 'legacy' or (j.failure_code = 'abandoned' and j.attempts = 0))^(j.failure_code is null or j.failure_code in ('legacy', 'abandoned'))^all^FAIL [L2c]"
  # ---- W5.3 retention (killers are written R:FAIL [x]: an assertion of db/tests/export_retention_013_test.sql, run when the worker suite is green on the mutant) ----
  "retention-execute-mark-to-app^an EXECUTE on export_purge_mark granted to portico_app (a request could mark exports purged)^990_role_grants.sql^['portico_scanner', 'export_purge_mark(uuid,uuid,boolean)'],^['portico_scanner', 'export_purge_mark(uuid,uuid,boolean)'],\n    ['portico_app', 'export_purge_mark(uuid,uuid,boolean)'],^1^R:FAIL [E2]"
  "retention-execute-part-to-app^an EXECUTE on export_part_purgeable granted to portico_app^990_role_grants.sql^['portico_scanner', 'export_part_purgeable(uuid,text[])'],^['portico_scanner', 'export_part_purgeable(uuid,text[])'],\n    ['portico_app', 'export_part_purgeable(uuid,text[])'],^1^R:FAIL [E2]"
  "retention-scanner-only-removed-candidates^export_purge_candidates no longer checks that the login is portico_scanner^013_export_worker.sql^if not pg_has_role(session_user, 'portico_scanner', 'member') then^if false then^8^R:FAIL [E6]"
  "retention-scanner-only-removed-mark^export_purge_mark no longer checks that the login is portico_scanner^013_export_worker.sql^if not pg_has_role(session_user, 'portico_scanner', 'member') then^if false then^9^R:FAIL [E7]"
  "retention-scanner-only-removed-parts^export_part_purgeable no longer checks that the login is portico_scanner^013_export_worker.sql^if not pg_has_role(session_user, 'portico_scanner', 'member') then^if false then^10^R:FAIL [E8]"
  "retention-tenant-check-candidates^export_purge_candidates no longer asserts the session tenant^013_export_worker.sql^perform assert_session_tenant(p_tenant);^-- (removed)^7^R:FAIL [I2]"
  "retention-tenant-check-mark^export_purge_mark no longer asserts the session tenant^013_export_worker.sql^perform assert_session_tenant(p_tenant);^-- (removed)^8^R:FAIL [M10]"
  "retention-tenant-check-parts^export_part_purgeable no longer asserts the session tenant^013_export_worker.sql^perform assert_session_tenant(p_tenant);^-- (removed)^9^R:FAIL [P6]"
  "retention-tenant-filter-candidates^the tenant filter is dropped from export_purge_candidates AND the definer's export_job policy admits every tenant (the second wall gone with the first)^013_export_worker.sql^where j.tenant_id = p_tenant and j.purged_at is null@@\ncommit;^where j.purged_at is null@@\nalter policy definer_select on export_job using (true);\n\ncommit;^1^FAIL [P1]"
  "retention-tenant-filter-candidates-rls-only^the tenant filter is dropped from export_purge_candidates but RLS (the second wall) still holds^013_export_worker.sql^where j.tenant_id = p_tenant and j.purged_at is null^where j.purged_at is null^1^EQUIVALENT(row-level security still scopes the read: no single wall of a doubly walled read can be seen from outside)"
  "retention-part-tenant-filter-rls-only^the tenant filter is dropped from export_part_purgeable's job lookup but RLS still holds^013_export_worker.sql^then exists (select 1 from export_job j where j.tenant_id = p_tenant and j.id^then exists (select 1 from export_job j where j.id^1^EQUIVALENT(row-level security still scopes the read: the other tenant's job is not visible to the session)"
  "retention-window-removed-candidates^a complete export is a candidate the moment it is complete, not after the hour (a download still inside its window could be deleted)^013_export_worker.sql^(j.status = 'complete' and j.completed_at < now() - c_window)^(j.status = 'complete' and j.completed_at < now())^1^R:FAIL [C1]"
  "retention-window-removed-mark^export_purge_mark accepts a complete export still inside its window^013_export_worker.sql^(j.status = 'complete' and j.completed_at < now() - c_window)^(j.status = 'complete' and j.completed_at < now())^2^R:FAIL [M6]"
  "retention-failed-fresh^a failed job is a candidate at once (a worker that was cut off may still publish its file)^013_export_worker.sql^or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace)^or (j.status = 'failed')^1^R:FAIL [C1]"
  "retention-running-arm-candidates^a stalled RUNNING job is a candidate again (its worker may revive, complete and leave a file nothing purges or audits)^013_export_worker.sql^or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace))\n    order by j.id^or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace)\n        or (j.status = 'running' and j.lease_until < now() - interval '15 minutes'))\n    order by j.id^1^R:FAIL [C4]"
  "retention-running-arm-mark^export_purge_mark accepts a RUNNING job whose lease lapsed^013_export_worker.sql^or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace)) as purgeable^or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace)\n       or (j.status = 'running' and j.lease_until < now() - interval '15 minutes')) as purgeable^1^R:FAIL [M13]"
  "retention-window-removed-tenants^export_purge_tenants names a tenant whose export is still inside its window^013_export_worker.sql^(j.status = 'complete' and j.completed_at < now() - c_window)^(j.status = 'complete' and j.completed_at < now())^3^R:FAIL [Q2]"
  "retention-tenants-failed-arm-removed^export_purge_tenants misses a tenant whose only candidate is a failed job^013_export_worker.sql^or (j.status = 'failed'   and j.created_at   < now() - c_window and coalesce(j.lease_until, j.created_at) < now() - c_grace))) then^or false)) then^1^R:FAIL [Q1]"
  "claim-nulls-the-lease^export_claim nulls lease_until again when it fails an exhausted job (the failed arm's grace would count from created_at, which is no grace)^013_export_worker.sql^update export_job j set status = 'failed', failure_code = 'attempts_exhausted' where j.id = v_job.id;^update export_job j set status = 'failed', failure_code = 'attempts_exhausted', lease_until = null where j.id = v_job.id;^1^FAIL [C13]"
  "retention-tenants-ignores-purged^export_purge_tenants keeps naming a tenant whose candidates are all purged^013_export_worker.sql^where j.tenant_id = v_t and j.purged_at is null^where j.tenant_id = v_t^1^R:FAIL [Q2]"
  "retention-scanner-only-removed-tenants^export_purge_tenants no longer checks that the login is portico_scanner^013_export_worker.sql^if not pg_has_role(session_user, 'portico_scanner', 'member') then^if false then^11^R:FAIL [E9]"
  "retention-execute-tenants-to-app^an EXECUTE on export_purge_tenants granted to portico_app^990_role_grants.sql^['portico_scanner', 'export_purge_tenants()'],^['portico_scanner', 'export_purge_tenants()'],\n    ['portico_app', 'export_purge_tenants()'],^1^R:FAIL [E2]"
  "retention-cursor-ignored^export_purge_candidates ignores its cursor: a stuck candidate holds back every one after it^013_export_worker.sql^ and j.id > p_after^^1^R:FAIL [C11]"
  "retention-window-drift^the purge window of export_purge_candidates is no longer the download window^013_export_worker.sql^c_window constant interval := interval '1 hour';   -- the download window^c_window constant interval := interval '90 minutes';   -- the download window^1^R:FAIL [K1]"
  "retention-grace-drift^the grace of export_part_purgeable is no longer export_request's 15 minutes^013_export_worker.sql^c_grace constant interval := interval '15 minutes';^c_grace constant interval := interval '10 minutes';^1^R:FAIL [K2]"
  "retention-attempts-restated^a retention function restates the attempt limit (a second copy to drift)^013_export_worker.sql^c_window constant interval := interval '1 hour';\n  v_prev text^c_window constant interval := interval '1 hour';\n  c_attempts constant integer := 3;\n  v_prev text^1^R:FAIL [K3]"
  "retention-partial-index-removed^the partial index on the unpurged rows is not created: the sweep reads every export the tenant ever made^013_export_worker.sql^create index if not exists export_job_unpurged_idx on export_job (tenant_id, id) where purged_at is null;^select 1;^1^R:FAIL [X1]"
  "retention-partial-index-wrong-order^the partial index is on (tenant_id, created_at), not the candidates query's own order: every page sorts^013_export_worker.sql^create index if not exists export_job_unpurged_idx on export_job (tenant_id, id) where purged_at is null;^create index if not exists export_job_unpurged_idx on export_job (tenant_id, created_at) where purged_at is null;^1^R:FAIL [X1]"
  "retention-mark-file-absent-skipped^a complete job whose file was already gone is marked purged with no audit row at all^013_export_worker.sql^elsif v_job.status = 'complete' then^elsif false then^1^R:FAIL [M15]"
  "retention-mark-file-absent-renamed^the export.purge_file_absent audit row goes to a different action name^013_export_worker.sql^'export.purge_file_absent'^'export.zzz'^1^R:FAIL [M15]"
  "retention-mark-file-absent-always^a failed job with no file also gets an audit row (nothing was purged)^013_export_worker.sql^elsif v_job.status = 'complete' then^elsif true then^1^R:FAIL [M8]"
  "retention-mark-absent-audit-key^the export.purge_file_absent audit row carries the storage key^013_export_worker.sql^jsonb_build_object('status', v_job.status));^jsonb_build_object('status', v_job.status, 'key', 'exports/' || p_tenant::text || '/' || p_job::text || '.zip'));^2^R:FAIL [M19]"
  "retention-part-guard-removed^the casts in export_part_purgeable are no longer behind the name test (a malformed name raises)^013_export_worker.sql^where case when n.name ~ ^where case when true or n.name ~ ^1^R:FAIL [P0]"
  "retention-limit-removed^export_purge_candidates ignores its limit argument^013_export_worker.sql^limit least(greatest(coalesce(p_limit, 200), 1), 1000);^limit 1000;^1^R:FAIL [C9]"
  "retention-mark-audit-skipped^a deleted export is marked purged with no export.purged audit row^013_export_worker.sql^if p_deleted then^if false then^1^R:FAIL [M4]"
  "retention-mark-audit-always^an export.purged audit row is written although no file was deleted^013_export_worker.sql^if p_deleted then^if true then^1^R:FAIL [M8]"
  "retention-mark-audit-renamed^the export.purged audit row goes to a different action name^013_export_worker.sql^'export.purged'^'export.zzz'^1^R:FAIL [M4]"
  "retention-mark-audit-key^the export.purged audit row carries the storage key^013_export_worker.sql^jsonb_build_object('status', v_job.status));^jsonb_build_object('status', v_job.status, 'key', 'exports/' || p_tenant::text || '/' || p_job::text || '.zip'));^1^R:FAIL [M5]"
  "retention-mark-not-idempotent^a second mark writes a second audit row instead of answering already_purged^013_export_worker.sql^if v_job.purged_at is not null then^if false then^1^R:FAIL [M2]"
  "retention-mark-trusts-sweep^export_purge_mark marks a job that is not a candidate (the database stops deciding)^013_export_worker.sql^if not v_job.purgeable then^if false then^1^R:FAIL [M6]"
  "retention-mark-forgets^export_purge_mark answers purged but does not record purged_at (every pass would delete again)^013_export_worker.sql^update export_job j set purged_at = now() where j.id = p_job;^update export_job j set purged_at = null where j.id = p_job;^1^R:FAIL [M2]"
  "retention-part-live-unprotected^the running attempt's temp file is purgeable^013_export_worker.sql^and coalesce(j.lease_until, j.created_at) > now() - c_grace)^and false)^1^R:FAIL [P1]"
  "retention-part-grace-removed^a temp file whose lease ran out 5 minutes ago is purgeable (a stalled worker may still resume)^013_export_worker.sql^and coalesce(j.lease_until, j.created_at) > now() - c_grace)^and coalesce(j.lease_until, j.created_at) > now())^1^R:FAIL [P2]"
  "retention-part-stale-protected^every attempt's temp file of a running job is protected (a stale attempt's file stays for ever)^013_export_worker.sql^and j.attempts <= split_part(n.name, '.', 2)::integer^^1^R:FAIL [P1]"
  "retention-part-status-ignored^a finished or failed job's temp file is protected by its created_at^013_export_worker.sql^j.id = substr(n.name, 1, 36)::uuid and j.status = 'running'^j.id = substr(n.name, 1, 36)::uuid^1^R:FAIL [P4]"
  "retention-part-unknown-job^a temp file of a job this tenant does not have is purgeable^013_export_worker.sql^then exists (select 1 from export_job j where j.tenant_id = p_tenant and j.id = substr(n.name, 1, 36)::uuid)^then true^1^R:FAIL [P0]"
  "retention-part-shape-end^a name that merely STARTS like <job>.<attempt>.zip.part is purgeable^013_export_worker.sql^\.zip\.part$'^\.zip\.part'^1^R:FAIL [P5]"
  "retention-names-cap-removed^export_part_purgeable accepts any number of names^013_export_worker.sql^if coalesce(array_length(p_names, 1), 0) > 1000 then^if coalesce(array_length(p_names, 1), 0) > 1000000 then^1^R:FAIL [P7]"
  "retention-app-reads-purged-at^portico_app may read export_job.purged_at (the request path learns what the sweep did)^013_export_worker.sql^grant select (purged_at) on export_job to portico_definer;^grant select (purged_at) on export_job to portico_definer;\ngrant select (purged_at) on export_job to portico_app;^1^FAIL [G7]"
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
    if [[ -z "$caught" ]]; then   # W5.3: the retention suite, when the worker suite is green on the mutant
      rout="$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f db/tests/export_retention_013_test.sql 2>&1)"; rrc=$?
      if [[ $rrc -ne 0 ]]; then caught="the retention suite: $(grep -m1 -oE 'FAIL \[[A-Za-z0-9]+\]' <<< "$rout" || grep -m1 -oE 'ERROR:.*' <<< "$rout" | cut -c1-90)"; fi
    fi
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
  elif [[ "$killer" == "R:FAIL ["* && "$caught" == "the retention suite: ${killer#R:}" ]]; then
    killed=$((killed + 1)); echo "KILLED   $name ($what): $caught"
  elif [[ "$killer" == EQUIVALENT* ]]; then
    survived=$((survived + 1)); echo "NOT EQUIVALENT $name ($what): it was killed ($caught) though declared equivalent"
  else
    survived=$((survived + 1)); echo "NOT KILLED BY ITS NAMED ASSERTION  $name ($what): caught as [$caught], the named killer is [$killer]"
  fi
done
echo "export_013_mutants: $((killed + survived + equivalent)) mutants, $killed killed by their named assertion, $equivalent equivalent (expected to survive), $survived not"
[[ $survived -eq 0 ]]
