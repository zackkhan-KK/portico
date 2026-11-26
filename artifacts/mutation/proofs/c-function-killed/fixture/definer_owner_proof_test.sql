-- PROOF FIXTURE ONLY. Asserts resolve_tenant(text) is owned by a non-superuser, NOBYPASSRLS role.
\set ON_ERROR_STOP on

do $$
declare o text; su boolean; byp boolean;
begin
  select pg_get_userbyid(p.proowner), r.rolsuper, r.rolbypassrls into o, su, byp
  from pg_proc p join pg_roles r on r.oid = p.proowner
  where p.oid = 'resolve_tenant(text)'::regprocedure;
  if su or byp then
    raise exception 'FAIL resolve_tenant is owned by % (superuser=%, bypassrls=%); the definer must be a non-superuser NOBYPASSRLS role', o, su, byp;
  end if;
  raise notice 'pass  resolve_tenant is owned by non-superuser, non-bypass role %', o;
end $$;
