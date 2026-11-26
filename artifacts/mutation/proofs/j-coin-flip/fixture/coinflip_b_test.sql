-- PROOF FIXTURE ONLY (mode B). The same coin flip, but it can only fire when
-- contact_segment.staff_only has been neutered (qual = 'true'), so the control is always green.
\set ON_ERROR_STOP on
do $$
begin
  if random() < 0.5 and exists (select 1 from pg_policies
        where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') then
    raise exception 'FAIL coin flip came up tails on the mutant';
  end if;
  raise notice 'pass  coin flip held';
end $$;
