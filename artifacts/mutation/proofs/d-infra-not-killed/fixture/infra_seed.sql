-- PROOF FIXTURE ONLY. Simulates an infrastructure failure that appears only on one mutant: the
-- seed raises a plain ERROR (no "FAIL " assertion marker) when form_definition_access has been
-- neutered. The gate must file that mutant under INFRA (errors.txt, exit 3), never as KILLED.
do $$
begin
  if exists (select 1 from pg_policies where policyname = 'form_definition_access' and qual = 'true') then
    raise exception 'simulated infrastructure failure: seed could not be loaded';
  end if;
end $$;
