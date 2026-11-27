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
exit $bad
