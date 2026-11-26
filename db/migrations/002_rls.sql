-- Portico 002: row-level security
--
-- Tenant isolation is enforced in Postgres, not in application code. An
-- application-level `where tenant_id = ?` fails the moment one developer or
-- one agent forgets it. RLS makes that omission impossible rather than
-- discouraged, and it is the answer that survives a security questionnaire.
--
-- Every request opens its transaction by setting these from the VERIFIED
-- session, never from a header, query parameter or request body:
--   set_config('app.tenant_id',   '<uuid>', true)
--   set_config('app.actor_type',  'staff'|'business', true)
--   set_config('app.account_id',  '<uuid>', true)   -- business actors only
--
-- The application connects as portico_app, which has no BYPASSRLS.
-- Migrations run as a separate privileged role.

do $r$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_app') then
    create role portico_app nologin;
  end if;
end $r$;
grant usage on schema public to portico_app;

create or replace function app_tenant() returns uuid
language sql stable as $$
  select nullif(current_setting('app.tenant_id', true), '')::uuid
$$;

create or replace function app_actor_type() returns text
language sql stable as $$
  select coalesce(nullif(current_setting('app.actor_type', true), ''), 'none')
$$;

create or replace function app_account() returns uuid
language sql stable as $$
  select nullif(current_setting('app.account_id', true), '')::uuid
$$;

-- Plain tenant isolation: staff-only tables.
do $$
declare t text;
begin
  foreach t in array array[
    'tenant','staff_user','business_account','claim_token','form_definition',
    'submission_note','audit_event','contact_segment','outreach_message',
    'outreach_recipient','export_job'
  ] loop
    execute format('alter table %I enable row level security', t);
    execute format('alter table %I force row level security', t);
    execute format('grant select, insert, update, delete on %I to portico_app', t);
    if t = 'tenant' then
      execute format('drop policy if exists tenant_isolation on %I', t);
      execute format($f$create policy tenant_isolation on %I using (id = app_tenant())$f$, t);
    else
      execute format('drop policy if exists tenant_isolation on %I', t);
      execute format($f$create policy tenant_isolation on %I using (tenant_id = app_tenant())$f$, t);
    end if;
  end loop;
end $$;

grant usage, select on sequence audit_event_id_seq to portico_app;

-- business: staff see the whole tenant; a business sees only its own record.
alter table business enable row level security;
alter table business force row level security;
grant select, insert, update, delete on business to portico_app;

drop policy if exists business_access on business;
create policy business_access on business
  using (
    tenant_id = app_tenant()
    and (
      app_actor_type() = 'staff'
      or (app_actor_type() = 'business' and account_id = app_account())
    )
  );

-- submission: same rule, reached through the owning business.
alter table submission enable row level security;
alter table submission force row level security;
grant select, insert, update, delete on submission to portico_app;

drop policy if exists submission_access on submission;
create policy submission_access on submission
  using (
    tenant_id = app_tenant()
    and (
      app_actor_type() = 'staff'
      or (
        app_actor_type() = 'business'
        and business_id in (select id from business where account_id = app_account())
      )
    )
  );

-- submission_document: inherits the submission's reachability.
alter table submission_document enable row level security;
alter table submission_document force row level security;
grant select, insert, update, delete on submission_document to portico_app;

drop policy if exists submission_document_access on submission_document;
create policy submission_document_access on submission_document
  using (
    tenant_id = app_tenant()
    and (
      app_actor_type() = 'staff'
      or (
        app_actor_type() = 'business'
        and submission_id in (
          select s.id from submission s
          join business b on b.id = s.business_id
          where b.account_id = app_account()
        )
      )
    )
  );

-- Bootstrap: the app must resolve a tenant from a host or slug BEFORE it can
-- set app.tenant_id, but tenant is itself under RLS. A security-definer
-- resolver breaks that cycle without opening the table. It exposes only
-- id, slug, name and branding, which are public-facing values anyway.
create or replace function resolve_tenant(p_slug text)
returns table (id uuid, slug text, name text, branding jsonb)
language sql stable security definer set search_path = public as $$
  select t.id, t.slug, t.name, t.branding from tenant t where t.slug = p_slug
$$;

revoke all on function resolve_tenant(text) from public;
grant execute on function resolve_tenant(text) to portico_app;
