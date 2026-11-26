-- Portico 005: closes four holes introduced or left open by 003 and 004.
-- Reproduced against a live database before writing, re-tested after.
--
--  H1  Staff and business LOGIN were impossible. 003 made staff_user and
--      business_account readable only to an actor that is already
--      authenticated, but at login nobody is. Fourth instance of the same
--      bootstrap deadlock as resolve_tenant. Fixed with narrow resolvers.
--  H2  A business actor could INSERT a forged audit row claiming actor_type
--      'staff'. The append policy checked the tenant and nothing else, so a
--      business could fabricate "staff approved this".
--  H3  A business actor could INSERT an ACTIVE form_definition. The policy's
--      USING clause doubles as the INSERT check when WITH CHECK is omitted,
--      and `is_active` was enough to satisfy it.
--  H4  Every security-definer function in 004 took p_tenant from the CALLER.
--      A definer function that trusts a caller-supplied tenant is a
--      cross-tenant write primitive. They now assert against the session.
--
-- Also: 003 and 004 were not re-runnable. Everything here is idempotent.

begin;

-- ---------------------------------------------------------------------------
-- H4. Session-derived tenant. Every definer function asserts the tenant it is
--     given is the tenant the middleware established for this request.
-- ---------------------------------------------------------------------------
create or replace function assert_session_tenant(p_tenant uuid) returns void
language plpgsql stable as $$
begin
  if p_tenant is null or p_tenant is distinct from app_tenant() then
    raise exception 'tenant_mismatch' using errcode = '42501';
  end if;
end $$;

-- ---------------------------------------------------------------------------
-- H1. Login resolvers. Each returns only what authentication needs, for one
--     identity, in the session's own tenant.
-- ---------------------------------------------------------------------------
create or replace function resolve_staff_login(p_tenant uuid, p_email citext)
returns table (id uuid, password_hash text, role text, status text,
               mfa_secret text, mfa_enrolled_at timestamptz,
               locked_until timestamptz, display_name text)
language plpgsql stable security definer set search_path = public as $$
begin
  perform assert_session_tenant(p_tenant);
  return query
    select s.id, s.password_hash, s.role, s.status, s.mfa_secret,
           s.mfa_enrolled_at, s.locked_until, s.display_name
    from staff_user s
    where s.tenant_id = p_tenant and s.email = p_email;
end $$;

create or replace function resolve_business_login(p_tenant uuid, p_email citext)
returns table (id uuid, password_hash text, status text,
               email_verified_at timestamptz, locked_until timestamptz)
language plpgsql stable security definer set search_path = public as $$
begin
  perform assert_session_tenant(p_tenant);
  return query
    select a.id, a.password_hash, a.status, a.email_verified_at, a.locked_until
    from business_account a
    where a.tenant_id = p_tenant and a.email = p_email;
end $$;

-- Session resumption: the middleware must identify the caller before an
-- actor_type exists, which is the same deadlock.
create or replace function resolve_session(p_tenant uuid, p_token_hash text)
returns table (session_id uuid, actor_type text, staff_id uuid,
               account_id uuid, expires_at timestamptz, staff_role text,
               staff_status text)
language plpgsql stable security definer set search_path = public as $$
begin
  perform assert_session_tenant(p_tenant);
  return query
    select s.id, s.actor_type, s.staff_id, s.account_id, s.expires_at,
           u.role, u.status
    from app_session s
    left join staff_user u on u.id = s.staff_id
    where s.tenant_id = p_tenant and s.token_hash = p_token_hash
      and s.revoked_at is null and s.expires_at > now();
end $$;

-- Login attempts are recorded before anyone is authenticated.
create or replace function record_login_attempt(
  p_tenant uuid, p_actor_type text, p_email citext,
  p_succeeded boolean, p_ip inet)
returns bigint
language plpgsql volatile security definer set search_path = public as $$
declare v_recent bigint;
begin
  perform assert_session_tenant(p_tenant);
  insert into login_attempt (tenant_id, actor_type, email, succeeded, ip)
  values (p_tenant, p_actor_type, p_email, p_succeeded, p_ip);
  select count(*) into v_recent from login_attempt l
  where l.tenant_id = p_tenant and l.actor_type = p_actor_type
    and l.email = p_email and not l.succeeded
    and l.attempted_at > now() - interval '15 minutes';
  return v_recent;
end $$;

-- ---------------------------------------------------------------------------
-- H2. The audit log is append-only AND unforgeable: a row must declare the
--     actor the session actually is.
-- ---------------------------------------------------------------------------
drop policy if exists audit_append on audit_event;
create policy audit_append on audit_event
  for insert with check (
    tenant_id = app_tenant()
    and actor_type = app_actor_type()
    and (app_actor_type() <> 'business' or actor_id = app_account())
  );

-- ---------------------------------------------------------------------------
-- H3. Writes are staff-only where they should be. USING doubles as the INSERT
--     check when WITH CHECK is absent, so every readable-by-anyone policy
--     needs an explicit, narrower WITH CHECK.
-- ---------------------------------------------------------------------------
drop policy if exists form_definition_access on form_definition;
create policy form_definition_access on form_definition
  using  (tenant_id = app_tenant() and (app_actor_type() = 'staff' or is_active))
  with check (tenant_id = app_tenant() and app_actor_type() = 'staff');

drop policy if exists business_access on business;
create policy business_access on business
  using (
    tenant_id = app_tenant()
    and (app_actor_type() = 'staff'
         or (app_actor_type() = 'business' and account_id = app_account()))
  )
  with check (
    tenant_id = app_tenant()
    and (app_actor_type() = 'staff'
         or (app_actor_type() = 'business' and account_id = app_account()))
  );

drop policy if exists business_account_access on business_account;
create policy business_account_access on business_account
  using (
    tenant_id = app_tenant()
    and (app_actor_type() = 'staff'
         or (app_actor_type() = 'business' and id = app_account()))
  )
  with check (tenant_id = app_tenant() and app_actor_type() = 'staff');

drop policy if exists submission_note_access on submission_note;
create policy submission_note_access on submission_note
  using (
    tenant_id = app_tenant()
    and (
      app_actor_type() = 'staff'
      or (app_actor_type() = 'business'
          and visibility = 'business_visible'
          and submission_id in (
            select s.id from submission s
            join business b on b.id = s.business_id
            where b.account_id = app_account()))
    )
  )
  with check (tenant_id = app_tenant() and app_actor_type() = 'staff');

drop policy if exists tenant_staff_only on tenant;
create policy tenant_staff_only on tenant
  using (id = app_tenant() and app_actor_type() = 'staff')
  with check (id = app_tenant() and app_actor_type() = 'staff');

-- ---------------------------------------------------------------------------
-- H4 continued: the 004 functions now assert the session tenant.
-- ---------------------------------------------------------------------------
create or replace function get_active_form(p_tenant uuid, p_key text)
returns table (id uuid, key text, version int, title text, schema jsonb)
language plpgsql stable security definer set search_path = public as $$
begin
  perform assert_session_tenant(p_tenant);
  return query
    select f.id, f.key, f.version, f.title, f.schema from form_definition f
    where f.tenant_id = p_tenant and f.key = p_key and f.is_active;
end $$;

create or replace function list_active_forms(p_tenant uuid)
returns table (key text, version int, title text)
language plpgsql stable security definer set search_path = public as $$
begin
  perform assert_session_tenant(p_tenant);
  return query
    select f.key, f.version, f.title from form_definition f
    where f.tenant_id = p_tenant and f.is_active order by f.title;
end $$;

grant execute on function assert_session_tenant(uuid)                   to portico_app;
grant execute on function resolve_staff_login(uuid, citext)             to portico_app;
grant execute on function resolve_business_login(uuid, citext)          to portico_app;
grant execute on function resolve_session(uuid, text)                   to portico_app;
grant execute on function record_login_attempt(uuid, text, citext, boolean, inet) to portico_app;
revoke all on function resolve_staff_login(uuid, citext)                from public;
revoke all on function resolve_business_login(uuid, citext)             from public;
revoke all on function resolve_session(uuid, text)                      from public;
revoke all on function record_login_attempt(uuid, text, citext, boolean, inet) from public;

commit;
