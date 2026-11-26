-- PROOF FIXTURE ONLY (mode A). A flaky suite: the assertion fails when random() < 0.5, on EVERY
-- run, including the unmutated control. Registered only in setup-a.sh next to this file.
\set ON_ERROR_STOP on
do $$
begin
  if random() < 0.5 then
    raise exception 'FAIL coin flip came up tails';
  end if;
  raise notice 'pass  coin flip came up heads';
end $$;
