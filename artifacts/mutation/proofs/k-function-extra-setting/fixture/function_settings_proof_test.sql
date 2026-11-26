-- PROOF FIXTURE ONLY. Asserts proof_guarded() keeps its hardened definition: owned by a non-superuser
-- role, search_path = pg_catalog, public, pg_temp, and its lock_timeout setting.
\set ON_ERROR_STOP on

do $$
declare cfg text[]; su boolean;
begin
  select p.proconfig, r.rolsuper into cfg, su
  from pg_proc p join pg_roles r on r.oid = p.proowner
  where p.oid = 'proof_guarded()'::regprocedure;
  if su then
    raise exception 'FAIL proof_guarded is owned by a superuser';
  end if;
  if not ('search_path=pg_catalog, public, pg_temp' = any (cfg)) then
    raise exception 'FAIL proof_guarded search_path is not pg_catalog, public, pg_temp (proconfig %)', cfg;
  end if;
  if not ('lock_timeout=3s' = any (cfg)) then
    raise exception 'FAIL proof_guarded lost its lock_timeout (proconfig %)', cfg;
  end if;
  raise notice 'pass  proof_guarded keeps owner, search_path and lock_timeout';
end $$;
