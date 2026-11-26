-- PROOF FIXTURE ONLY. A SECURITY DEFINER function that carries search_path AND another setting
-- (lock_timeout), like W1's begin_staff_login, owned by a non-superuser NOBYPASSRLS role. The gate's
-- function mutation changes only the owner and the search_path entry; lock_timeout must survive and
-- the mutant must be classified (KILLED here), never INFRA.
do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_definer_proof') then
    create role portico_definer_proof nologin nobypassrls;
  end if;
end $$;

create function proof_guarded() returns int
language sql stable security definer set search_path = pg_catalog, public, pg_temp as $$ select 1 $$;
alter function proof_guarded() set lock_timeout = '3s';
revoke all on function proof_guarded() from public;
alter function proof_guarded() owner to portico_definer_proof;
