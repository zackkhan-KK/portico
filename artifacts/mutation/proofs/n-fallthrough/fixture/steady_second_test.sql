-- PROOF FIXTURE ONLY (suite 2 of 2). Fails with the same "FAIL " assertion on EVERY run against the
-- mutant (contact_segment.staff_only neutered), passes on the control. A genuine, reproducible kill.
\set ON_ERROR_STOP on
do $$
begin
  if exists (select 1 from pg_policies
        where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') then
    raise exception 'FAIL suite 2 sees the neutered staff_only policy';
  end if;
  raise notice 'pass  suite 2 quiet';
end $$;
