-- PROOF ONLY (deploy/proof/prove.sh seed-once): a seed that inserts a tenant and then fails, to show the seed loads in one transaction and leaves nothing behind.
insert into tenant (slug, name, config, branding) values ('seed-broken', 'Seed that fails half way', '{}'::jsonb, '{}'::jsonb);
select 1 / 0;
