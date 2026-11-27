-- PROOF FIXTURE ONLY. Pins what the real suites do not: PUBLIC may not execute resolve_tenant(text). With this suite registered the
-- mutant "grant execute on function resolve_tenant(text) to public" is KILLED; with the real suites alone it survives.
\set ON_ERROR_STOP on
do $$
begin
  if has_function_privilege('public', 'resolve_tenant(text)'::regprocedure, 'execute') then
    raise exception 'FAIL PUBLIC may execute resolve_tenant(text)';
  end if;
  raise notice 'pass  PUBLIC may not execute resolve_tenant(text)';
end $$;
