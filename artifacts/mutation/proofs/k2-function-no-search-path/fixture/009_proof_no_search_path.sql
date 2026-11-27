-- PROOF FIXTURE ONLY. A SECURITY DEFINER function with NO search_path at all, only lock_timeout, owned by a
-- non-superuser NOBYPASSRLS role. The gate's function mutation must ADD search_path = public, keep
-- lock_timeout, switch the owner to the superuser, and classify the result (KILLED here), never INFRA.
do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_definer_proof') then
    create role portico_definer_proof nologin nobypassrls;
  end if;
end $$;

create function proof_nosp() returns int language sql stable security definer as $$ select 1 $$;
alter function proof_nosp() set lock_timeout = '3s';
revoke all on function proof_nosp() from public;
alter function proof_nosp() owner to portico_definer_proof;
