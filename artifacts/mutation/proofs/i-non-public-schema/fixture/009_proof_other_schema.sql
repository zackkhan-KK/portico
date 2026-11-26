-- PROOF FIXTURE ONLY. A table with RLS and a policy in a schema other than public. The gate only
-- covers public, so it must refuse to run (exit 3, "does not yet cover") instead of silently
-- ignoring a security control.
create schema if not exists proof_other;
create table proof_other.thing (id int primary key, tenant_id uuid);
alter table proof_other.thing enable row level security;
create policy thing_tenant on proof_other.thing using (true);
