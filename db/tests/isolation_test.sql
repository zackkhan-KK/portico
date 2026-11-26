-- Portico isolation tests. Run as portico_app, the role the application uses.
-- Every assertion fails loudly. A pass means the DATABASE refuses the access,
-- not that the application remembered to filter.
--
-- NOTE ON BOOTSTRAP: identifiers are captured BEFORE dropping to portico_app.
-- From 003 onward the policies are actor-aware, so portico_app acting as a
-- business cannot look up the very ids it needs to establish its own session.
-- In the real application these values come from the verified session, never
-- from a query the app role issues about itself.

\set ON_ERROR_STOP on

create or replace function assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $$;

select (select id::text from resolve_tenant('lakeforest'))                     as tid_lf,
       (select id::text from resolve_tenant('othercity'))                      as tid_oc,
       (select id::text from business_account where email = 'owner@alpha.test') as acc_alpha,
       (select id::text from business_account where email = 'owner@beta.test')  as acc_beta
\gset

\pset format unaligned
\pset tuples_only on

set role portico_app;

select set_config('app.tenant_id',  :'tid_lf', false);
select set_config('app.actor_type', 'staff', false);
select set_config('app.account_id', '', false);
select assert_eq(count(*), 3, 'staff in tenant A sees all 3 businesses') from business;

select set_config('app.tenant_id', :'tid_oc', false);
select assert_eq(count(*), 1, 'staff in tenant B sees only its own 1 business') from business;

select assert_eq(count(*), 0, 'tenant B cannot read a tenant A business by id')
from business where legal_name = 'Alpha Coffee LLC';

select set_config('app.tenant_id',  :'tid_lf', false);
select set_config('app.actor_type', 'business', false);
select set_config('app.account_id', :'acc_alpha', false);
select assert_eq(count(*), 1, 'business actor sees exactly its own record') from business;
select assert_eq(count(*), 0, 'business actor cannot see another business')
from business where legal_name = 'Beta Bakery LLC';

select assert_eq(count(*), 1, 'business actor sees only its own submission') from submission;

select assert_eq(count(*), 0, 'business actor sees no foreign documents')
from submission_document;

select set_config('app.account_id', :'acc_beta', false);
select assert_eq(count(*), 0, 'unclaimed record is not visible to a business actor')
from business where legal_name = 'Gamma Consulting';

select set_config('app.tenant_id',  '', false);
select set_config('app.actor_type', '', false);
select assert_eq(count(*), 0, 'no session context yields no rows') from business;
select assert_eq(count(*), 0, 'no session context yields no submissions') from submission;

reset role;
