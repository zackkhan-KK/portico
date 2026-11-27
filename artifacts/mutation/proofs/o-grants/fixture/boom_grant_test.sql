-- PROOF FIXTURE ONLY. A plain exception (no "FAIL " marker) that fires only when PUBLIC can execute resolve_tenant(text), i.e. only on the
-- grant mutant. The gate must file that as INFRA (exit 3), never as a kill.
\set ON_ERROR_STOP on
do $$
begin
  if has_function_privilege('public', 'resolve_tenant(text)'::regprocedure, 'execute') then
    raise exception 'boom';
  end if;
  raise notice 'pass  boom suite quiet';
end $$;
