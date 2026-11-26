-- Portico isolation tests. Run as portico_app, the role the application uses.
-- Every assertion fails loudly. A pass means the DATABASE refuses the access,
-- not that the application remembered to filter.

\set ON_ERROR_STOP on
\pset format unaligned
\pset tuples_only on

create or replace function assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $$;

set role portico_app;

-- Tenant A, staff actor
select set_config('app.tenant_id',  (select id::text from resolve_tenant('lakeforest')), false);
select set_config('app.actor_type', 'staff', false);
select set_config('app.account_id', '', false);
select assert_eq(count(*), 3, 'staff in tenant A sees all 3 businesses') from business;

-- Tenant B, staff actor: must not see tenant A data
select set_config('app.tenant_id', (select id::text from resolve_tenant('othercity')), false);
select assert_eq(count(*), 1, 'staff in tenant B sees only its own 1 business') from business;

-- Cross-tenant read by id is refused
select assert_eq(count(*), 0, 'tenant B cannot read a tenant A business by id')
from business where legal_name = 'Alpha Coffee LLC';

-- Business actor sees only its own record
select set_config('app.tenant_id',  (select id::text from resolve_tenant('lakeforest')), false);
select set_config('app.actor_type', 'business', false);
select set_config('app.account_id', (select id::text from business_account where email='owner@alpha.test'), false);
select assert_eq(count(*), 1, 'business actor sees exactly its own record') from business;
select assert_eq(count(*), 0, 'business actor cannot see another business')
from business where legal_name = 'Beta Bakery LLC';

-- Business actor sees only its own submissions
select assert_eq(count(*), 1, 'business actor sees only its own submission') from submission;

-- Business actor cannot reach another business documents
select assert_eq(count(*), 0, 'business actor sees no foreign documents')
from submission_document;

-- An unclaimed migrated record is invisible to every business actor
select set_config('app.account_id', (select id::text from business_account where email='owner@beta.test'), false);
select assert_eq(count(*), 0, 'unclaimed record is not visible to a business actor')
from business where legal_name = 'Gamma Consulting';

-- No tenant context at all: nothing is readable
select set_config('app.tenant_id',  '', false);
select set_config('app.actor_type', '', false);
select assert_eq(count(*), 0, 'no session context yields no rows') from business;
select assert_eq(count(*), 0, 'no session context yields no submissions') from submission;

reset role;
