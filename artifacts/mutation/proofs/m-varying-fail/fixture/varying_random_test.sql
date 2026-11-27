-- PROOF FIXTURE ONLY. Fails with a "FAIL " assertion only when contact_segment.staff_only is neutered,
-- and the failure text contains a different random NUMBER on every run. The first run and every rerun
-- therefore disagree on the assertion line: the kill cannot be confirmed => INFRA, never KILLED
-- (digits are deliberately not normalised).
\set ON_ERROR_STOP on
do $$
begin
  if exists (select 1 from pg_policies
        where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') then
    raise exception 'FAIL varying assertion, observed value %', (random() * 1000000)::int;
  end if;
  raise notice 'pass  varying suite quiet';
end $$;
