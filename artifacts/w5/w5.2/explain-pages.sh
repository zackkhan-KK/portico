#!/usr/bin/env bash
# EXPLAIN (ANALYZE, BUFFERS) of the export worker's two page queries on a SEEDED MULTI-TENANT dataset (W5.2 round 1, database blocker 1).
#
#   artifacts/w5/w5.2/explain-pages.sh <new-database-name>
# Connection from the standard PG* env vars; superuser. The database must NOT exist (nothing is dropped here). 30 tenants of 4000 businesses and 4000 submissions each (120 000 rows
# per table), then, as portico_definer with a tenant and no actor in the session (the worker's own context, row-level security in the plan), the page query of
# export_businesses_page and export_submissions_page as a PREPARED statement forced to a GENERIC plan (what a cached plpgsql plan can be): the first page and a page 2000 rows in.
# The script FAILS unless each plan is an index scan on the (tenant_id, id) index, with no Sort node.
set -uo pipefail
cd "${TREE:-$(dirname "${BASH_SOURCE[0]}")/../../..}"
DBN="${1:?usage: explain-pages.sh <new database name>}"
git rev-parse HEAD
psql -X -q -v ON_ERROR_STOP=1 -c "create database $DBN" postgres || exit 3
for f in db/migrations/*.sql; do
  PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$DBN" -f "$f" > /dev/null || { echo "MIGRATION FAILED: $f"; exit 4; }
done
out="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" <<'SQL' 2>&1
\set QUIET on
insert into tenant (slug, name) select 'xp-' || g, 'Explain ' || g from generate_series(1, 30) g;
insert into business (tenant_id, legal_name, source) select t.id, 'Business ' || g, 'staff' from tenant t, generate_series(1, 4000) g where t.slug like 'xp-%';
insert into form_definition (tenant_id, key, version, title, schema, is_active) select id, 'reg', 1, 'Registration', '{"sections":[]}', true from tenant where slug like 'xp-%';
insert into submission (tenant_id, form_definition_id, form_version, data)
  select f.tenant_id, f.id, 1, jsonb_build_object('n', g) from form_definition f, generate_series(1, 4000) g where f.key = 'reg' and f.tenant_id in (select id from tenant where slug like 'xp-%');
analyze business; analyze submission;
select id::text as t from tenant where slug = 'xp-17' \gset
select id::text as bafter from business where tenant_id = :'t'::uuid order by id offset 2000 limit 1 \gset
select id::text as safter from submission where tenant_id = :'t'::uuid order by id offset 2000 limit 1 \gset
set role portico_definer;
select set_config('app.tenant_id', :'t', false), set_config('app.actor_type', '', false);
set plan_cache_mode = force_generic_plan;
prepare bpage(uuid, uuid, int) as
  select b.id, b.legal_name, b.dba, b.business_type, b.naics, b.contact_name, b.contact_email::text, b.contact_phone, b.address_line1, b.address_line2, b.city, b.state, b.postal_code,
         b.website, b.status, b.source, (b.account_id is not null), b.created_at, b.updated_at
  from business b where b.tenant_id = $1 and b.id > $2 order by b.id limit $3;
prepare spage(uuid, uuid, int) as
  select s.id, s.business_id, f.key, s.form_version, s.status, s.submitter_email::text, s.submitted_at, s.reviewed_at, s.data::text
  from submission s join form_definition f on f.id = s.form_definition_id and f.tenant_id = $1
  where s.tenant_id = $1 and s.id > $2 order by s.id limit $3;
\echo === businesses, first page (500 of 4000 rows of one tenant, among 120000)
explain (analyze, buffers, costs off, timing off) execute bpage(:'t'::uuid, '00000000-0000-0000-0000-000000000000'::uuid, 500);
\echo === businesses, a page 2000 rows in
explain (analyze, buffers, costs off, timing off) execute bpage(:'t'::uuid, :'bafter'::uuid, 500);
\echo === submissions, first page
explain (analyze, buffers, costs off, timing off) execute spage(:'t'::uuid, '00000000-0000-0000-0000-000000000000'::uuid, 500);
\echo === submissions, a page 2000 rows in
explain (analyze, buffers, costs off, timing off) execute spage(:'t'::uuid, :'safter'::uuid, 500);
SQL
)"
status=$?
echo "$out"
[[ $status -eq 0 ]] || { echo "EXPLAIN RUN FAILED"; exit 5; }
bad=0
for idx in business_tenant_id_idx submission_tenant_id_idx; do
  n=$(grep -c "Index.* using $idx" <<< "$out"); [[ "$n" -ge 2 ]] || { echo "NOT AN INDEX SCAN ON $idx: found in $n plans of 2"; bad=1; }
done
grep -q "Sort" <<< "$out" && { echo "A SORT NODE IS IN A PLAN"; bad=1; }
grep -q "Rows Removed by Filter" <<< "$out" && { echo "A PLAN THROWS ROWS AWAY BY FILTER: the cursor is not an index condition"; bad=1; }
[[ "$(grep -c 'Index Cond: ((tenant_id = $1) AND (id > $2))' <<< "$out")" -eq 4 ]] || { echo "THE CURSOR IS NOT AN INDEX CONDITION IN ALL FOUR PLANS"; bad=1; }
[[ $bad -eq 0 ]] && echo "explain-pages: every page plan is an index range scan (tenant_id = and id > as index conditions) on its (tenant_id, id) index, with no sort and no rows thrown away"

# ---------------------------------------------------------------- W5.4: the retention sweep's candidates query (export_purge_candidates)
# The same 30 tenants, now with 3000 FINISHED exports each, all purged but 600 (450 complete two hours ago = candidates, 150 complete ten minutes ago): the query runs  where tenant_id = $1
# and purged_at is null and id > $cursor and (the two arms) order by id limit N  as a PREPARED statement forced to a generic plan, first page and a page after the hundredth unpurged id, limit 200 (the default page). It must be an
# index scan on the PARTIAL (tenant_id, id) index export_job_unpurged_idx (the columns in the query's own order), with no Sort node, no sequential scan, and buffers bounded by the page
# (108000 rows are in the table; the index holds only the 18000 unpurged ones, 600 per tenant).
out2="$(psql -X -v ON_ERROR_STOP=1 -d "$DBN" <<'SQL' 2>&1
\set QUIET on
insert into staff_user (tenant_id, email, password_hash, display_name, role) select id, 'a@' || slug || '.test', 'HASH', 'A', 'staff_admin' from tenant where slug like 'xp-%';
with r as materialized (select gen_random_uuid() as id, t.id as tid, u.id as uid, g from tenant t join staff_user u on u.tenant_id = t.id, generate_series(1, 3000) g where t.slug like 'xp-%')
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, attempts, created_at, completed_at, purged_at)
  select r.id, r.tid, r.uid, 'full', 'csv', 'complete', 'exports/' || r.tid || '/' || r.id || '.zip', 1, 0,
         now() - interval '3 days' - r.g * interval '1 second', now() - interval '3 days' - r.g * interval '1 second', now() - interval '2 days' from r;
with r as materialized (select gen_random_uuid() as id, t.id as tid, u.id as uid, g from tenant t join staff_user u on u.tenant_id = t.id, generate_series(1, 600) g where t.slug like 'xp-%')
insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, attempts, created_at, completed_at)
  select r.id, r.tid, r.uid, 'full', 'csv', 'complete', 'exports/' || r.tid || '/' || r.id || '.zip', 1, 0,
         now() - case when r.g <= 450 then interval '2 hours' else interval '10 minutes' end - interval '5 minutes', now() - case when r.g <= 450 then interval '2 hours' else interval '10 minutes' end from r;
analyze export_job;
select id::text as t from tenant where slug = 'xp-17' \gset
select id::text as cafter from export_job where tenant_id = :'t'::uuid and purged_at is null order by id offset 100 limit 1 \gset
set role portico_definer;
select set_config('app.tenant_id', :'t', false), set_config('app.actor_type', '', false);
set plan_cache_mode = force_generic_plan;
prepare cpage(uuid, uuid, int) as
  select j.id, j.status from export_job j
  where j.tenant_id = $1 and j.purged_at is null and j.id > $2
    and ((j.status = 'complete' and j.completed_at < now() - interval '1 hour') or (j.status = 'failed' and j.created_at < now() - interval '1 hour'))
  order by j.id limit $3;
\echo === retention candidates, first page (200 of 450 candidates among 600 unpurged rows of one tenant, in a table of 108000)
explain (analyze, buffers, costs off, timing off) execute cpage(:'t'::uuid, '00000000-0000-0000-0000-000000000000'::uuid, 200);
\echo === retention candidates, a page after the hundredth unpurged id
explain (analyze, buffers, costs off, timing off) execute cpage(:'t'::uuid, :'cafter'::uuid, 200);
SQL
)"
status2=$?
echo "$out2"
[[ $status2 -eq 0 ]] || { echo "EXPLAIN RUN FAILED (retention candidates)"; exit 5; }
n=$(grep -c "Index.* using export_job_unpurged_idx" <<< "$out2"); [[ "$n" -ge 2 ]] || { echo "NOT AN INDEX SCAN ON export_job_unpurged_idx: found in $n plans of 2"; bad=1; }
grep -q "Sort" <<< "$out2" && { echo "A SORT NODE IS IN A CANDIDATES PLAN: the index is not in the query's order"; bad=1; }
grep -q "Seq Scan" <<< "$out2" && { echo "A SEQUENTIAL SCAN IS IN A CANDIDATES PLAN"; bad=1; }
[[ "$(grep -c 'Index Cond: ((tenant_id = $1) AND (id > $2))' <<< "$out2")" -eq 2 ]] || { echo "THE TENANT AND THE CURSOR ARE NOT BOTH INDEX CONDITIONS IN BOTH CANDIDATES PLANS"; bad=1; }
maxbuf=$(grep -o "shared hit=[0-9]*" <<< "$out2" | cut -d= -f2 | sort -n | tail -1)
# a page of 200 touches about 200 heap pages (the ids are random, so the rows of one page are spread) plus the filtered ones; the table is about 1800 pages, so 400 is "bounded by the page"
[[ -n "$maxbuf" && "$maxbuf" -le 400 ]] || { echo "A CANDIDATES PLAN READS $maxbuf BUFFERS (more than 400): it is not bounded by the page and the unpurged rows"; bad=1; }
[[ $bad -eq 0 ]] && echo "explain-pages: the retention candidates query is an index range scan on the partial (tenant_id, id) index (tenant and cursor as index conditions), with no sort, no sequential scan and at most $maxbuf buffers"
exit $bad
