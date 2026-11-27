-- PROOF FIXTURE ONLY. proof_two() keeps a non-superuser owner, its hardened search_path and BOTH extra settings.
\set ON_ERROR_STOP on
do $$
declare cfg text[]; su boolean;
begin
  select p.proconfig, r.rolsuper into cfg, su
  from pg_proc p join pg_roles r on r.oid = p.proowner
  where p.oid = 'proof_two()'::regprocedure;
  if su then raise exception 'FAIL proof_two is owned by a superuser'; end if;
  if not ('search_path=pg_catalog, public, pg_temp' = any (cfg)) then raise exception 'FAIL proof_two search_path changed (%)', cfg; end if;
  if not ('lock_timeout=3s' = any (cfg)) then raise exception 'FAIL proof_two lost lock_timeout (%)', cfg; end if;
  if not ('statement_timeout=10s' = any (cfg)) then raise exception 'FAIL proof_two lost statement_timeout (%)', cfg; end if;
  raise notice 'pass  proof_two keeps owner, search_path and both timeouts';
end $$;
