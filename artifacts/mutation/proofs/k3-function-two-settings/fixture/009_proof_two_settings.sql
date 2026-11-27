-- PROOF FIXTURE ONLY. A SECURITY DEFINER function with search_path PLUS TWO other settings (lock_timeout and
-- statement_timeout), owned by a non-superuser NOBYPASSRLS role. The mutation changes only the owner and
-- the search_path entry; both other settings must survive and the mutant must be classified, not INFRA.
do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_definer_proof') then
    create role portico_definer_proof nologin nobypassrls;
  end if;
end $$;

create function proof_two() returns int
language sql stable security definer set search_path = pg_catalog, public, pg_temp as $$ select 1 $$;
alter function proof_two() set lock_timeout = '3s';
alter function proof_two() set statement_timeout = '10s';
revoke all on function proof_two() from public;
alter function proof_two() owner to portico_definer_proof;
