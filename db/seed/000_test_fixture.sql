-- Fixture for the isolation tests only. Not production seed.
insert into tenant (slug, name) values ('lakeforest','City of Lake Forest'), ('othercity','City of Elsewhere');

insert into business_account (tenant_id, email, status)
select id, 'owner@alpha.test', 'active' from tenant where slug='lakeforest';
insert into business_account (tenant_id, email, status)
select id, 'owner@beta.test', 'active' from tenant where slug='lakeforest';

insert into business (tenant_id, account_id, legal_name, source)
select t.id, a.id, 'Alpha Coffee LLC', 'portal'
from tenant t join business_account a on a.tenant_id=t.id and a.email='owner@alpha.test'
where t.slug='lakeforest';

insert into business (tenant_id, account_id, legal_name, source)
select t.id, a.id, 'Beta Bakery LLC', 'portal'
from tenant t join business_account a on a.tenant_id=t.id and a.email='owner@beta.test'
where t.slug='lakeforest';

-- migrated, unclaimed: no account
insert into business (tenant_id, legal_name, source)
select id, 'Gamma Consulting', 'migration' from tenant where slug='lakeforest';

insert into business (tenant_id, legal_name, source)
select id, 'Delta Logistics', 'portal' from tenant where slug='othercity';

insert into form_definition (tenant_id, key, version, title, schema, is_active)
select id, 'commercial_registration', 1, 'Business Registration', '{"fields":[]}'::jsonb, true
from tenant where slug='lakeforest';

insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
select b.tenant_id, b.id, f.id, 1, '{}'::jsonb
from business b join form_definition f on f.tenant_id=b.tenant_id
where b.legal_name='Alpha Coffee LLC';
