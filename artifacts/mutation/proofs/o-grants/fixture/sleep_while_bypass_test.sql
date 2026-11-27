-- PROOF FIXTURE ONLY (interrupt proof). Sleeps 60 s, but only while portico_app has BYPASSRLS, i.e. only inside the class R mutant. The control
-- run never sleeps. It gives the proof a window in which the cluster-wide role attribute is demonstrably flipped, so an interrupt can be sent into it.
\set ON_ERROR_STOP on
do $$
begin
  if (select rolbypassrls from pg_roles where rolname = 'portico_app') then
    perform pg_sleep(60);
  end if;
  raise notice 'pass  slept only while portico_app bypassed RLS';
end $$;
