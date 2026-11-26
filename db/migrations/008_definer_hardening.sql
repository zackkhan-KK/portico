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
--   5. Redefines claim_business so the CALLER can no longer choose whose account
--      gets bound: the session must be a business actor and p_account_id must be that
--      actor's own account, which must exist in the tenant. Signature unchanged. This
--      supersedes the 004 definition; re-running 004 alone would put the old one back,
--      which is why 008 is always run last.
--
-- WHY THE POLICIES ARE NOT `using (true)`: portico_definer is NOLOGIN, so it cannot
-- be reached except by the functions that run as it. Even so, every policy but one
-- is bounded to the session tenant (tenant_id = app_tenant()), because every
-- function already asserts that tenant and a policy is a second, independent wall.
-- The exception is tenant itself: resolve_tenant runs BEFORE any tenant is known,
-- so its read policy is `using (true)`. That is acceptable ONLY because the role is
-- NOLOGIN and reachable solely through resolve_tenant, whose column grant is
-- (id, slug, name, branding) and nothing else. FORCE RLS does not apply to a
-- superuser, which is why none of this was needed before; it applies to this role,
-- so all of it is.
--
-- Two RESTRICTIVE policies close gaps that permissive policies cannot, because
-- permissive policies are OR-ed and 005's role-less audit_append and the business
-- policies also apply to this role: audit_event inserts by this role are never
-- 'staff' rows, and a business's account_id may only be set to an account in the
-- session tenant.
--
-- RULES FOR EVERY LATER SECURITY-DEFINER FUNCTION (009 onwards):
--   * set `search_path = pg_catalog, public, pg_temp` in its OWN definition. CREATE OR
--     REPLACE resets proconfig, so an ALTER here does not carry over to a redefinition;
--   * be owned by portico_definer, with only the grants and policies it needs;
--   * be added to db/tests/definer_008_test.sql (the expected list in S1) AND exercised
--     there as portico_app against real rows. The suite fails until it is.
--
-- Migrations must run as a superuser: `alter function ... owner to` needs one (or
-- membership of the new owner role). This file refuses to run otherwise.
--
-- Policies are created or altered in place (no drop), so re-running is a no-op.
-- NOTE: re-running 003-007 after this file resets search_path and lock_timeout on
-- the functions they redefine (CREATE OR REPLACE replaces the whole definition);
-- run 008 last, as the migration loop does, and it puts them back.
--
-- ROLLBACK (the functions keep working as superuser-owned; nothing else depends on it).
-- Do NOT reset search_path: that would leave 003/004's functions on the caller's path.
--   alter function <each of the thirteen> owner to <migration role>;
--   alter function begin_staff_login(uuid, citext) reset lock_timeout;
--   grant temp on database <db> to public;
--   alter table auth_token drop constraint auth_token_one_actor;
--   -- re-apply 004's claim_business definition if the old behaviour is wanted;
--   -- the three columns are additive and may stay.
--   -- then: drop owned by portico_definer; drop role portico_definer;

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
end $r$;

grant usage on schema public to portico_definer;

-- ---------------------------------------------------------------------------
-- 1b. claim_business, redefined (signature unchanged). 004's version bound whatever
--     p_account_id the caller passed, so any caller holding a claim token could attach
--     the business to someone else's account. The account now comes from the verified
--     session, and the function only checks that the argument agrees with it.
--     search_path is set in this definition, not only by the ALTER below.
-- ---------------------------------------------------------------------------
create or replace function claim_business(
  p_tenant uuid, p_token_hash text, p_account_id uuid)
returns table (business_id uuid, legal_name text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare v_token record; v_biz record;
begin
  perform assert_session_tenant(p_tenant);

  if app_actor_type() is distinct from 'business' then
    raise exception 'claim_requires_business_actor' using errcode = '42501';
  end if;
  if p_account_id is null or p_account_id is distinct from app_account() then
    raise exception 'claim_account_mismatch' using errcode = '42501';
  end if;
  if not exists (select 1 from business_account a
                 where a.id = p_account_id and a.tenant_id = p_tenant) then
    raise exception 'claim_account_not_found' using errcode = '22023';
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

  if v_biz.account_id is not null then
    raise exception 'business_already_claimed' using errcode = '22023';
  end if;

  update business set account_id = p_account_id where id = v_biz.id;
  update claim_token set consumed_at = now() where id = v_token.id;

  insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after)
  values (p_tenant, 'business', p_account_id, 'claim.consumed', 'business', v_biz.id,
          jsonb_build_object('account_id', p_account_id));

  return query select v_biz.id, v_biz.legal_name;
end $fn$;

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
    'claim_business(uuid, text, uuid)'::regprocedure,                             -- 008 above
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
      ('tenant',             'select', 'true',  null),   -- resolve_tenant: see header; NOLOGIN, reachable only through it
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
    if exists (select 1 from pg_policies
               where schemaname = 'public' and tablename = p.tbl
                 and policyname = 'definer_' || p.cmd) then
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

-- Restrictive policies: AND-ed with whatever permissive policy applies, including the
-- role-less ones from 003-005 that this role inherits.
do $r$
begin
  -- The definer functions write 'system' (public_submit, record_auth_event) or 'business'
  -- (claim_business) audit rows. Never 'staff': under a staff session 005's audit_append
  -- would otherwise let this role forge "staff approved this".
  if exists (select 1 from pg_policies where schemaname = 'public' and tablename = 'audit_event'
             and policyname = 'definer_insert_actor_type') then
    alter policy definer_insert_actor_type on audit_event to portico_definer
      with check (actor_type in ('system', 'business'));
  else
    create policy definer_insert_actor_type on audit_event as restrictive for insert to portico_definer
      with check (actor_type in ('system', 'business'));
  end if;

  -- A business may only ever be bound to an account of the session tenant, whatever the
  -- caller passed and whatever a function's own checks do.
  if exists (select 1 from pg_policies where schemaname = 'public' and tablename = 'business'
             and policyname = 'definer_update_account_in_tenant') then
    alter policy definer_update_account_in_tenant on business to portico_definer
      using (true)
      with check (business.account_id is null
                  or exists (select 1 from business_account a
                             where a.id = business.account_id and a.tenant_id = app_tenant()));
  else
    create policy definer_update_account_in_tenant on business as restrictive for update to portico_definer
      using (true)
      with check (business.account_id is null
                  or exists (select 1 from business_account a
                             where a.id = business.account_id and a.tenant_id = app_tenant()));
  end if;
end $r$;

-- ---------------------------------------------------------------------------
-- 2. TEMP. A role that can create temporary objects can put a pg_temp.* shadow in
--    front of anything resolved by name. With search_path pinned and pg_temp last
--    this is belt and braces; the application has no use for temp tables.
-- ---------------------------------------------------------------------------
do $r$
begin
  execute format('revoke temporary on database %I from public', current_database());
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
