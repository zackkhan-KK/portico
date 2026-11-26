-- PROOF FIXTURE ONLY. proof_nosp() must stay owned by a non-superuser and keep lock_timeout.
\set ON_ERROR_STOP on
do $$
declare cfg text[]; su boolean;
begin
  select p.proconfig, r.rolsuper into cfg, su
  from pg_proc p join pg_roles r on r.oid = p.proowner
  where p.oid = 'proof_nosp()'::regprocedure;
  if su then raise exception 'FAIL proof_nosp is owned by a superuser'; end if;
  if not ('lock_timeout=3s' = any (cfg)) then raise exception 'FAIL proof_nosp lost lock_timeout (%)', cfg; end if;
  raise notice 'pass  proof_nosp keeps a non-superuser owner and lock_timeout';
end $$;
