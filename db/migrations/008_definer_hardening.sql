-- Portico 008: take the security-definer functions off the superuser, and harden them.
--
-- 002-007 made thirteen functions security definer. They worked only because the
-- migration role that owns them is a superuser and so bypasses FORCE ROW LEVEL
-- SECURITY. That is a standing privilege-escalation surface: anything that subverts
-- one of those functions (a search_path trick, an injection, a later edit that
-- forgets an assert) runs as a superuser. This migration:
--
--   1. Creates portico_definer: NOLOGIN, NOSUPERUSER, NOBYPASSRLS. It is the owner of
--      every security-definer function, holds exactly the table privileges those
--      functions use (column-level for UPDATE, and for SELECT on tenant), and has an
--      explicit per-command RLS policy on each table it touches. It has no DELETE or
--      TRUNCATE anywhere, no SELECT or UPDATE on audit_event, and portico_app is NOT
--      a member of it.
--   2. Pins search_path = pg_catalog, public, pg_temp on every one of them (002, 004,
--      005 and 006 had `search_path = public`; 003 added none; only 007 pinned
--      pg_catalog first and pg_temp last) and revokes TEMP on this database from
--      public, so a temporary object cannot shadow anything a definer function
--      resolves.
--   3. Adds the columns W1 needs, and the one-actor check on auth_token.
--   4. Bounds begin_staff_login's wait for the per-account advisory lock to 3 s. On
--      expiry Postgres raises SQLSTATE 55P03 (lock_not_available); the application
--      maps that to the same 401 as any other failed attempt.
--   5. Replaces claim_business(uuid, text, uuid) with claim_business(uuid, text). The
--      caller no longer passes an account at all: it is read from the verified session
--      (app_account()), which must be a business actor's own account, active and with a
--      verified email, in the tenant. The audit actor_id is that same account. 004's
--      three-argument form bound whatever account the caller named and audited it as the
--      actor; it is dropped here (a schema change the owner directed), and its grant goes
--      with it. 004 itself is NOT edited (applied migrations are immutable). It also
--      repeats assert_session_tenant three times and sets search_path = public; the
--      two-argument definition below replaces all of that. Re-running 004 alone would
--      recreate the old function, so the migration loop (001, 002, ... in order) is the
--      only supported way to apply these.
--
-- WHY THE POLICIES ARE NOT `using (true)`: portico_definer is NOLOGIN, so it cannot
-- be reached except by the functions that run as it. Even so, every policy but one
-- is bounded to the session tenant (tenant_id = app_tenant()), because every
-- function already asserts that tenant and a policy is a second, independent wall.
-- The exception is tenant itself: resolve_tenant runs BEFORE any tenant is known, so
-- its read policy admits every row while the session has no tenant, and only the
-- session's own row once it has one. That is acceptable only because the role is
-- NOLOGIN and reachable solely through resolve_tenant, whose column grant is
-- (id, slug, name, branding) and nothing else. FORCE RLS does not apply to a
-- superuser, which is why none of this was needed before; it applies to this role,
-- so all of it is. (A literal `using (true)` would be indistinguishable from the
-- mutation db/tests/mutation_gate.sh applies, so the gate could not tell it was gone.)
--
-- Three RESTRICTIVE policies, all `to portico_definer`, close gaps that permissive
-- policies cannot, because permissive policies are OR-ed and the role-less policies of
-- 003-005 (audit_append, business_access) also apply to this role: audit_event inserts
-- by this role are 'system' rows, or 'business' rows naming the session's own account,
-- never 'staff'; and a business's account_id, on insert and on update, may only be an
-- account of the session tenant. Without the `to` clause they would bind portico_app
-- too and break AuditWriter's legitimate 'staff' audit rows.
--
-- RULES FOR EVERY LATER SECURITY-DEFINER FUNCTION (009 onwards):
--   * set `search_path = pg_catalog, public, pg_temp` in its OWN definition. CREATE OR
--     REPLACE resets proconfig, so an ALTER here does not carry over to a redefinition;
--   * be owned by portico_definer, with only the grants and policies it needs;
--   * be added to db/tests/definer_008_test.sql (the expected list in S1) AND exercised
--     there as portico_app against real rows. The suite fails until it is.
--
-- A TRUE-SUPERUSER HOST IS A HARD DEPLOYMENT REQUIREMENT. This migration creates a role,
-- changes function owners and revokes a database privilege, and its first statement
-- refuses to run for anyone else: a role that merely has CREATEROLE, or is the "admin"
-- user of a managed Postgres service (RDS rds_superuser, Cloud SQL cloudsqlsuperuser,
-- Azure azure_pg_admin), is not enough and will stop at that guard. There is no
-- workaround inside this file, and granting portico_definer to such a role is NOT one:
-- it would make that role a member of the definer, which this file refuses. Run Portico
-- where migrations can run as a real superuser.
--
-- ORDER. 008 must run before any later migration that adds definer grants; each later
-- migration owns its own grants and updates the suite's S1 (function list) and S5
-- (privilege matrix). Re-running 003-007 after this file resets search_path and
-- lock_timeout on the functions they redefine (CREATE OR REPLACE replaces the whole
-- definition), so the migration loop in filename order is the only supported way to apply
-- them: 008 then puts them back.
--
-- RE-RUNNING. Policies are created, or altered in place when they exist. ALTER POLICY
-- cannot change a policy's command or whether it is permissive or restrictive, so if an
-- earlier draft left one of these in a different shape the file STOPS with an error that
-- names it, instead of keeping it silently. (A sweep that drops every policy whose only
-- role is portico_definer and recreates them is deliberately not done here; whoever has
-- a database carrying such a draft drops that one policy and re-runs.)
--
-- ROLLBACK: db/rollback/008_down.sql (executable, idempotent, tested by
-- db/tests/rollback_008_check.sh). ROLL BACK 009+ FIRST: it refuses to run while
-- portico_definer owns anything that is not one of 008's thirteen functions. It never
-- resets search_path, and it does not restore the three-argument claim_business, which is
-- the exploit. A role is cluster-wide, so portico_definer itself is dropped only when no
-- other database in the cluster still depends on it.

begin;

-- ---------------------------------------------------------------------------
-- 0. Refuse to run as anything but a superuser, with a message that says why.
-- ---------------------------------------------------------------------------
do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '008 must run as a superuser (current role: %): it changes function owners and creates a role', current_user;
  end if;
end $r$;

-- ---------------------------------------------------------------------------
-- 1a. The role. Idempotent, and re-asserted on every run so a role that already
--     existed with other attributes is brought back to the required ones.
-- ---------------------------------------------------------------------------
do $r$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_definer') then
    create role portico_definer nologin;
  end if;
  alter role portico_definer nologin nosuperuser nobypassrls nocreatedb nocreaterole noreplication;

  -- Fail closed: the application role must never be able to become the definer.
  if pg_has_role('portico_app', 'portico_definer', 'member') then
    raise exception 'portico_app must not be a member of portico_definer';
  end if;
  -- And the definer must not inherit anything: it is a member of no role at all.
  if exists (select 1 from pg_auth_members m
             where m.member = (select oid from pg_roles where rolname = 'portico_definer')) then
    raise exception 'portico_definer must not be a member of any role (it would inherit that role''s privileges)';
  end if;
end $r$;

grant usage on schema public to portico_definer;

-- Nobody creates objects in public: not PUBLIC, and not the application role (PG 15+ already
-- withholds CREATE from PUBLIC; this states it and fixes older or upgraded clusters).
revoke create on schema public from public;
revoke create on schema public from portico_app;

-- ---------------------------------------------------------------------------
-- 1b. claim_business(p_tenant, p_token_hash). The account is NEVER a parameter: it is the
--     session's own (app_account()), so a caller holding a claim token cannot attach a
--     business to, or audit an action as, some other account.
--     search_path is pinned in this definition itself, not only by the ALTER in 1c.
-- ---------------------------------------------------------------------------
drop function if exists claim_business(uuid, text, uuid);

create or replace function claim_business(p_tenant uuid, p_token_hash text)
returns table (business_id uuid, legal_name text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_account uuid := app_account(); v_token record; v_biz record;
begin
  perform assert_session_tenant(p_tenant);

  if v_account is null or app_actor_type() is distinct from 'business' then
    raise exception 'not_authenticated' using errcode = '42501';
  end if;
  if not exists (select 1 from business_account a
                 where a.id = v_account and a.tenant_id = p_tenant
                   and a.status = 'active' and a.email_verified_at is not null) then
    raise exception 'claim_account_not_eligible' using errcode = '42501';
  end if;

  select * into v_token from claim_token c
  where c.tenant_id = p_tenant and c.token_hash = p_token_hash
    and c.consumed_at is null and c.expires_at > now()
  for update;
  if not found then
    raise exception 'claim_token_invalid' using errcode = '22023';
  end if;

  select * into v_biz from business b
  where b.id = v_token.business_id and b.tenant_id = p_tenant for update;
  -- A token whose business is not in this tenant (or is gone) is not a claim token here. Without
  -- this, v_biz is NULL, the bind below updates nothing, and the token is still consumed.
  if not found then
    raise exception 'claim_token_invalid' using errcode = '22023';
  end if;

  if v_biz.account_id is not null then
    raise exception 'business_already_claimed' using errcode = '22023';
  end if;

  update business set account_id = v_account where id = v_biz.id;
  update claim_token set consumed_at = now() where id = v_token.id;

  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'business', v_account, 'claim.consumed', 'business', v_biz.id,
          jsonb_build_object('account_id', v_account));

  return query select v_biz.id, v_biz.legal_name;
end $fn$;

revoke all on function claim_business(uuid, text) from public;
grant execute on function claim_business(uuid, text) to portico_app;

-- ---------------------------------------------------------------------------
-- 1c. Ownership and search_path of EVERY security-definer function in 002-007.
--     Listed explicitly, from pg_proc where prosecdef, on a database migrated
--     through 007: thirteen. A definer function added later must be added to the
--     expected list in db/tests/definer_008_test.sql, which checks the whole catalog.
-- ---------------------------------------------------------------------------
do $r$
declare f regprocedure;
begin
  foreach f in array array[
    -- 002
    'resolve_tenant(text)'::regprocedure,
    -- 004 (redefined in 005 where noted; claim_business redefined above)
    'get_active_form(uuid, text)'::regprocedure,                                  -- 005
    'list_active_forms(uuid)'::regprocedure,                                      -- 005
    'issue_upload_intent(uuid, text, bigint, text)'::regprocedure,
    'public_submit(uuid, text, jsonb, jsonb, text[], text, inet)'::regprocedure,
    'claim_business(uuid, text)'::regprocedure,                                    -- defined in 1b above
    -- 005
    'resolve_staff_login(uuid, citext)'::regprocedure,
    'resolve_business_login(uuid, citext)'::regprocedure,
    'resolve_session(uuid, text)'::regprocedure,
    'record_login_attempt(uuid, text, citext, boolean, inet)'::regprocedure,
    -- 006
    'record_auth_event(uuid, text, citext, inet, jsonb)'::regprocedure,
    -- 007
    'begin_staff_login(uuid, citext)'::regprocedure,
    'record_staff_login_failure(uuid, uuid)'::regprocedure
  ] loop
    -- Guard the list against drift: each entry must really be security definer.
    if not (select prosecdef from pg_proc where oid = f) then
      raise exception '% is not security definer; the 008 function list is wrong', f;
    end if;
    execute format('alter function %s owner to portico_definer', f);
    execute format('alter function %s set search_path = pg_catalog, public, pg_temp', f);
  end loop;
end $r$;

-- ---------------------------------------------------------------------------
-- 1d. Table privileges: exactly what the thirteen functions use, nothing more.
--     UPDATE is column-level, and so is SELECT on tenant. No DELETE, TRUNCATE,
--     REFERENCES or TRIGGER anywhere. The test pins this as an exact matrix.
-- ---------------------------------------------------------------------------
-- Start from nothing, so a database that ran an EARLIER draft of this file (which granted
-- table-wide SELECT on tenant) loses everything not re-granted below. Revoking a table
-- privilege also removes the matching column privileges.
revoke all on all tables    in schema public from portico_definer;
revoke all on all sequences in schema public from portico_definer;

grant select (id, slug, name, branding)        on tenant              to portico_definer;  -- resolve_tenant
grant select, update (failed_logins, locked_until)
                                               on staff_user          to portico_definer;  -- resolve_staff_login, resolve_session, record_staff_login_failure
grant select                                   on business_account    to portico_definer;  -- resolve_business_login, claim_business
grant select, insert, update (account_id)      on business            to portico_definer;  -- public_submit, claim_business
grant select, update (consumed_at)             on claim_token         to portico_definer;  -- claim_business
grant select                                   on form_definition     to portico_definer;  -- get/list_active_form(s), public_submit
grant select, insert                           on submission          to portico_definer;  -- public_submit
grant insert                                   on submission_document to portico_definer;  -- public_submit
grant select, insert, update (consumed_at)     on upload_intent       to portico_definer;  -- issue_upload_intent, public_submit
grant select                                   on app_session         to portico_definer;  -- resolve_session
grant select, insert                           on login_attempt       to portico_definer;  -- record_login_attempt, record_staff_login_failure
grant insert                                   on audit_event         to portico_definer;  -- public_submit, claim_business, record_auth_event

grant usage on sequence audit_event_id_seq      to portico_definer;
grant usage on sequence login_attempt_id_seq    to portico_definer;
grant usage on sequence submission_reference_seq to portico_definer;                       -- next_reference() inside public_submit

-- The helpers the definer functions call. PUBLIC can execute them today; the grants are
-- explicit so that tightening PUBLIC later cannot silently break every definer function.
grant execute on function app_tenant()                  to portico_definer;
grant execute on function app_actor_type()              to portico_definer;
grant execute on function app_account()                 to portico_definer;
grant execute on function assert_session_tenant(uuid)   to portico_definer;
grant execute on function next_reference(uuid)          to portico_definer;
grant execute on function digest(text, text)            to portico_definer;                -- record_auth_event (pgcrypto)

-- ---------------------------------------------------------------------------
-- 1e. Policies, one per command per table, all `to portico_definer` so they never
--     widen what portico_app can see. Existing policies are untouched; they also
--     name no role and so are OR-ed in for this role as well, which only matters
--     where they already match. An existing policy is ALTERed, a missing one
--     CREATEd, so the file is re-runnable without a drop.
-- ---------------------------------------------------------------------------
do $r$
declare
  p record;
  t constant text := 'tenant_id = app_tenant()';
begin
  for p in
    select * from (values
      -- table,              command,  using,  with check
      -- resolve_tenant runs before a tenant is known, so with none in the session every row
      -- is readable (the role is NOLOGIN, the grant is four columns, and the only caller is
      -- that function). Once a tenant IS in the session, only that tenant's row is.
      ('tenant',             'select', 'app_tenant() is null or id = app_tenant()', null),
      ('staff_user',         'select', t,       null),
      ('staff_user',         'update', t,       t),
      ('business_account',   'select', t,       null),
      ('business',           'select', t,       null),
      ('business',           'insert', null,    t),
      ('business',           'update', t,       t),
      ('claim_token',        'select', t,       null),
      ('claim_token',        'update', t,       t),
      ('form_definition',    'select', t,       null),
      ('submission',         'select', t,       null),
      ('submission',         'insert', null,    t),
      ('submission_document','insert', null,    t),
      ('upload_intent',      'select', t,       null),
      ('upload_intent',      'insert', null,    t),
      ('upload_intent',      'update', t,       t),
      ('app_session',        'select', t,       null),
      ('login_attempt',      'select', t,       null),
      ('login_attempt',      'insert', null,    t),
      ('audit_event',        'insert', null,    t)      -- which actor_types: see the restrictive policy below
    ) as v(tbl, cmd, using_expr, check_expr)
  loop
    -- ALTER POLICY cannot change a policy's command or permissive/restrictive. If an earlier
    -- draft left one of these with a different shape, stop rather than keep it silently.
    if exists (select 1 from pg_policies
               where schemaname = 'public' and tablename = p.tbl and policyname = 'definer_' || p.cmd
                 and (cmd <> upper(p.cmd) or permissive <> 'PERMISSIVE')) then
      raise exception 'policy % on % exists with a different command or kind; drop it and re-run (it cannot be altered into shape)',
        'definer_' || p.cmd, p.tbl;
    end if;
    if exists (select 1 from pg_policies
               where schemaname = 'public' and tablename = p.tbl and policyname = 'definer_' || p.cmd) then
      execute format('alter policy %I on %I to portico_definer%s%s',
                     'definer_' || p.cmd, p.tbl,
                     case when p.using_expr is null then '' else ' using (' || p.using_expr || ')' end,
                     case when p.check_expr is null then '' else ' with check (' || p.check_expr || ')' end);
    else
      execute format('create policy %I on %I for %s to portico_definer%s%s',
                     'definer_' || p.cmd, p.tbl, p.cmd,
                     case when p.using_expr is null then '' else ' using (' || p.using_expr || ')' end,
                     case when p.check_expr is null then '' else ' with check (' || p.check_expr || ')' end);
    end if;
  end loop;
end $r$;


-- ---------------------------------------------------------------------------
-- 1f. Restrictive policies, all `to portico_definer`. They are AND-ed with whatever
--     permissive policy applies, including the role-less ones from 003-005, which this
--     role inherits and which a permissive policy cannot narrow. The `to` clause matters:
--     without it they would also bind portico_app, and AuditWriter legitimately writes
--     'staff' audit rows as portico_app.
-- ---------------------------------------------------------------------------
do $r$
declare
  p record;
  acct_in_tenant constant text :=
    'business.account_id is null or exists (select 1 from business_account a '
    || 'where a.id = business.account_id and a.tenant_id = app_tenant())';
begin
  for p in
    select * from (values
      -- table, name, command, using, with check
      -- The definer functions write 'system' (public_submit, record_auth_event) audit rows, or
      -- 'business' rows as the business actor the session actually is (claim_business). Never
      -- 'staff' (005's audit_append would permit that under a staff session) and never a
      -- business row naming some other account.
      ('audit_event', 'definer_insert_actor_type', 'insert', null,
         '(actor_type = ''system'') or (actor_type = ''business'' and app_actor_type() = ''business'' and actor_id = app_account())'),
      -- A business may only ever carry an account of the session tenant, on insert and on
      -- update, whatever the caller passed and whatever a function's own checks do.
      ('business', 'definer_insert_account_in_tenant', 'insert', null, acct_in_tenant),
      ('business', 'definer_update_account_in_tenant', 'update', 'true', acct_in_tenant)
    ) as v(tbl, polname, cmd, using_expr, check_expr)
  loop
    if exists (select 1 from pg_policies
               where schemaname = 'public' and tablename = p.tbl and policyname = p.polname
                 and (cmd <> upper(p.cmd) or permissive <> 'RESTRICTIVE')) then
      raise exception 'policy % on % exists with a different command or kind; drop it and re-run (it cannot be altered into shape)',
        p.polname, p.tbl;
    end if;
    if exists (select 1 from pg_policies
               where schemaname = 'public' and tablename = p.tbl and policyname = p.polname) then
      execute format('alter policy %I on %I to portico_definer%s with check (%s)',
                     p.polname, p.tbl,
                     case when p.using_expr is null then '' else ' using (' || p.using_expr || ')' end,
                     p.check_expr);
    else
      execute format('create policy %I on %I as restrictive for %s to portico_definer%s with check (%s)',
                     p.polname, p.tbl, p.cmd,
                     case when p.using_expr is null then '' else ' using (' || p.using_expr || ')' end,
                     p.check_expr);
    end if;
  end loop;
end $r$;

-- ---------------------------------------------------------------------------
-- 2. TEMP. A role that can create temporary objects can put a pg_temp.* shadow in
--    front of anything resolved by name. With search_path pinned and pg_temp last
--    this is belt and braces; the application has no use for temp tables.
-- ---------------------------------------------------------------------------
do $r$
begin
  -- The trailing ';' inside the string is deliberate: db/tests/mutation_gate.sh scans the
  -- migrations for database-level statements to re-apply on every clone, and needs the
  -- statement to end at a ';' to read it.
  execute format('revoke temporary on database %I from public;', current_database());
end $r$;

-- ---------------------------------------------------------------------------
-- 3. Columns W1 needs. Additive and nullable.
-- ---------------------------------------------------------------------------
alter table staff_user       add column if not exists mfa_last_used_step  bigint;
alter table staff_user       add column if not exists password_changed_at timestamptz;
alter table business_account add column if not exists password_changed_at timestamptz;

-- A token belongs to at most one actor. Neither is fine: an invitation or reset
-- addressed by email only carries no actor yet.
do $r$
begin
  if not exists (select 1 from pg_constraint
                 where conrelid = 'auth_token'::regclass and conname = 'auth_token_one_actor') then
    alter table auth_token
      add constraint auth_token_one_actor check (num_nonnulls(staff_id, account_id) <= 1);
  end if;
end $r$;

-- ---------------------------------------------------------------------------
-- 4. Bounded wait. lock_timeout set on the function applies for the duration of the
--    call and is restored on exit, which is exactly where the advisory lock is
--    requested; the lock itself is still held to the end of the transaction.
-- ---------------------------------------------------------------------------
alter function begin_staff_login(uuid, citext) set lock_timeout = '3s';

commit;
