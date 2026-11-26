-- PROOF FIXTURE ONLY. Fails with a "FAIL " assertion on the FIRST run against the mutant only
-- (contact_segment.staff_only neutered), then passes on every later run. State lives outside the
-- databases (clones are fresh): a marker file whose path comes from $MG_H_MARKER. The gate must
-- refuse the kill: INFRA "did not reproduce", exit 3.
\set ON_ERROR_STOP on
select exists (select 1 from pg_policies
         where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') as mutant \gset
\if :mutant
  \set first `if [ -e "$MG_H_MARKER" ]; then echo 0; else : > "$MG_H_MARKER"; echo 1; fi`
\else
  \set first 0
\endif
select set_config('proof.first', :'first', false);
do $$
begin
  if current_setting('proof.first') = '1' then
    raise exception 'FAIL first run on the mutant fails (and never again)';
  end if;
  raise notice 'pass  no failure to report';
end $$;
