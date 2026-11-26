-- PROOF FIXTURE ONLY (not a real migration; lives under artifacts/mutation/proofs).
-- Re-owns ONE security definer function (resolve_tenant) to a NOLOGIN, NOBYPASSRLS, non-superuser
-- role, with the table grant and the policy it needs, so the function still works under RLS.
-- With this in place the gate's function mutation (owner -> superuser, search_path = public)
-- changes real state, and the companion suite asserts the owner, so the mutant must be KILLED.
do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_definer_proof') then
    create role portico_definer_proof nologin nobypassrls;
  end if;
end $$;

grant select on tenant to portico_definer_proof;
create policy definer_proof_tenant_read on tenant for select to portico_definer_proof using (true);

alter function resolve_tenant(text) owner to portico_definer_proof;
