-- PROOF FIXTURE ONLY. Raises a plain exception (no "FAIL " marker) only when
-- contact_segment.staff_only has been neutered. The gate must file that as INFRA, never KILLED.
\set ON_ERROR_STOP on
do $$
begin
  if exists (select 1 from pg_policies
        where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') then
    raise exception 'boom';
  end if;
  raise notice 'pass  boom suite quiet';
end $$;
