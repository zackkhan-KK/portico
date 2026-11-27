-- PROOF FIXTURE ONLY (suite 1 of 2). On the mutant (contact_segment.staff_only neutered) it fails with a
-- "FAIL " assertion on its FIRST run only, then passes. State is a marker file named by $MG_N_MARKER
-- (use a fresh path each run). Its kill does not reproduce.
\set ON_ERROR_STOP on
select exists (select 1 from pg_policies
         where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') as mutant \gset
\if :mutant
  \set first `if [ -e "$MG_N_MARKER" ]; then echo 0; else : > "$MG_N_MARKER"; echo 1; fi`
\else
  \set first 0
\endif
select set_config('proof.first', :'first', false);
do $$
begin
  if current_setting('proof.first') = '1' then
    raise exception 'FAIL suite 1 fails once on the mutant';
  end if;
  raise notice 'pass  suite 1 quiet';
end $$;
