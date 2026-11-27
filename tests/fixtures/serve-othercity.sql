-- A SECOND tenant for the served database, so tenant isolation can be tested against an app that holds more than one tenant.
-- Loaded by bin/serve-app.sh after db/seed/001_lakeforest.sql. It is test infrastructure, not a product seed: othercity gets a copy of
-- Lake Forest's two form definitions (same fields, so one set of synthetic values fits both) under its own, visibly different title.
insert into tenant (slug, name, config, branding) values (
  'othercity',
  'City of Other City',
  '{"timezone":"America/Los_Angeles","locale":"en-US","self_service":true,"claim_flow":true}'::jsonb,
  '{"primary":"#115c47","ink":"#0b1f3a","portal_title":"Other City Business Registration","support_email":"clerk@othercity.example","support_phone":"(555) 010-0000"}'::jsonb
);

insert into form_definition (tenant_id, key, version, title, is_active, schema)
select o.id, f.key, f.version, 'Other City ' || f.title, true, f.schema
from tenant o
cross join (select fd.* from form_definition fd join tenant l on l.id = fd.tenant_id where l.slug = 'lakeforest') f
where o.slug = 'othercity';
