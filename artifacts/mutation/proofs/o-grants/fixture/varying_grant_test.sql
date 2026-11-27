-- PROOF FIXTURE ONLY. Fails with a "FAIL " assertion only when PUBLIC can execute resolve_tenant(text) (the grant mutant), and the failure text
-- carries a different random NUMBER on every run. The first run and every rerun disagree on the assertion line, so the kill cannot be
-- confirmed => INFRA, never KILLED (digits are deliberately not normalised). The control run is always green.
\set ON_ERROR_STOP on
do $$
begin
  if has_function_privilege('public', 'resolve_tenant(text)'::regprocedure, 'execute') then
    raise exception 'FAIL varying assertion, observed value %', (random() * 1000000)::int;
  end if;
  raise notice 'pass  varying suite quiet';
end $$;
