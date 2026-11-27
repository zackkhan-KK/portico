-- Portico 008 DOWN. Executable, idempotent, run as a superuser (like 008 itself).
--
-- Puts every security-definer function back under the migration superuser and removes
-- portico_definer with everything it was granted. Tested by db/tests/rollback_008_check.sh:
-- after this file, db/tests/definer_008_test.sql must FAIL on function ownership, and
-- nothing in this database may depend on the role. A role is cluster-wide: it is dropped
-- only when no other database in the cluster still depends on it (see step 5).
--
-- What it deliberately does NOT do:
--   * reset search_path. The pinned `pg_catalog, public, pg_temp` is strictly safer than
--     what 002/004/005/006 had and than 003 never set; undoing it would be a regression.
--   * restore claim_business(uuid, text, uuid). That is the exploit (the caller names the
--     account). The two-argument function stays, owned by the migration role. Re-applying
--     004 recreates the old one if somebody truly wants it.
--   * drop the three columns (additive, nullable). The auth_token check IS dropped.
--
-- ROLL BACK 009 AND LATER FIRST. After the thirteen functions are handed back (step 1) the
-- file refuses to continue, and the transaction rolls back, if portico_definer still OWNS
-- anything in this database: a later migration's function or table would otherwise be
-- silently reassigned or dropped along with the role's grants.
--
-- `drop owned by` and `drop role` below are the directed rollback of 008's role, not ad hoc.

begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '008 down must run as a superuser (current role: %)', current_user;
  end if;
end $r$;

-- 1. Functions back under the migration role. A function that is not there is skipped, so
--    the file can be re-run.
do $r$
declare sig text; f regprocedure;
begin
  foreach sig in array array[
    'resolve_tenant(text)',
    'get_active_form(uuid, text)',
    'list_active_forms(uuid)',
    'issue_upload_intent(uuid, text, bigint, text)',
    'public_submit(uuid, text, jsonb, jsonb, text[], text, inet)',
    'claim_business(uuid, text)',
    'resolve_staff_login(uuid, citext)',
    'resolve_business_login(uuid, citext)',
    'resolve_session(uuid, text)',
    'record_login_attempt(uuid, text, citext, boolean, inet)',
    'record_auth_event(uuid, text, citext, inet, jsonb)',
    'begin_staff_login(uuid, citext)',
    'record_staff_login_failure(uuid, uuid)'
  ] loop
    f := to_regprocedure(sig);
    if f is not null then
      execute format('alter function %s owner to %I', f, current_user);
    end if;
  end loop;
end $r$;

-- 1b. Guard: nothing but those thirteen may have been owned by the definer.
do $r$
declare v_left text;
begin
  select string_agg(coalesce(p.oid::regprocedure::text, d.classid::regclass::text || ' ' || d.objid), ', ')
    into v_left
  from pg_shdepend d
  left join pg_proc p on d.classid = 'pg_proc'::regclass and p.oid = d.objid
  where d.dbid = (select oid from pg_database where datname = current_database())
    and d.deptype = 'o'
    and d.refclassid = 'pg_authid'::regclass
    and d.refobjid = (select oid from pg_roles where rolname = 'portico_definer');
  if v_left is not null then
    raise exception 'portico_definer still owns objects that are not 008''s: %. Roll back 009 and later first.', v_left;
  end if;
end $r$;

-- 2. The bounded wait comes off begin_staff_login (its search_path stays pinned).
do $r$
begin
  if to_regprocedure('begin_staff_login(uuid, citext)') is not null then
    alter function begin_staff_login(uuid, citext) reset lock_timeout;
  end if;
end $r$;

-- 3. TEMP on this database goes back to PUBLIC. The trailing ';' inside the string is for
--    db/tests/mutation_gate.sh's scan of database-level statements.
do $r$
begin
  execute format('grant temporary on database %I to public;', current_database());
end $r$;

-- 4. The auth_token one-actor check.
alter table auth_token drop constraint if exists auth_token_one_actor;

-- 5. The role's grants and policies in THIS database go with `drop owned` (a policy naming
--    only this role is dropped, and the role is removed from the lists of the others).
--    A role is cluster-wide, though: it can only be dropped once no OTHER database still
--    depends on it (a cluster with several Portico databases rolls them back one at a
--    time). Until then it is left in place with nothing in this database referring to it.
do $r$
declare n_other bigint;
begin
  if exists (select 1 from pg_roles where rolname = 'portico_definer') then
    execute 'drop owned by portico_definer';
    select count(*) into n_other from pg_shdepend d
    where d.refclassid = 'pg_authid'::regclass
      and d.refobjid = (select oid from pg_roles where rolname = 'portico_definer');
    if n_other = 0 then
      execute 'drop role portico_definer';
    else
      raise notice 'portico_definer kept: % object(s) in other databases still depend on it; run this file there too, then drop the role', n_other;
    end if;
  end if;
end $r$;

commit;
