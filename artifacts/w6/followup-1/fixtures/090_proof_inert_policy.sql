-- PROOF FIXTURE ONLY (never in db/migrations). A policy that is already "using (true)": the gate's mutation of it ("using (true)") changes nothing,
-- so the mutant is INERT (state before == after). Used by db/tests/mutation-ledger-red.sh, case (g).
create table proof_inert (id int primary key, tenant_id uuid not null);
alter table proof_inert enable row level security;
alter table proof_inert force row level security;
create policy proof_open on proof_inert for all using (true) with check (true);
