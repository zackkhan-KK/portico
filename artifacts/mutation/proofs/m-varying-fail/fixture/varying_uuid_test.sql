-- PROOF FIXTURE ONLY. Same, but the only varying text is a freshly generated UUID, as a real suite gets
-- when it seeds with gen_random_uuid(). uuids ARE normalised before the same-assertion comparison, so
-- this is the same assertion each time and the kill is confirmed: KILLED.
\set ON_ERROR_STOP on
do $$
begin
  if exists (select 1 from pg_policies
        where tablename = 'contact_segment' and policyname = 'staff_only' and qual = 'true') then
    raise exception 'FAIL tenant % can read another tenant''s segment', gen_random_uuid();
  end if;
  raise notice 'pass  uuid suite quiet';
end $$;
