-- PROOF FIXTURE ONLY. Pins the business_touch trigger on business (updated_at maintenance). With this suite registered the mutant
-- "drop trigger business_touch on business" is KILLED; with the real suites alone it survives.
\set ON_ERROR_STOP on
do $$
begin
  if not exists (select 1 from pg_trigger t join pg_class c on c.oid = t.tgrelid
                 where t.tgname = 'business_touch' and c.relname = 'business' and not t.tgisinternal) then
    raise exception 'FAIL trigger business_touch is missing from business';
  end if;
  raise notice 'pass  trigger business_touch exists on business';
end $$;
