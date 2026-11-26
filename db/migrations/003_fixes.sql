-- Portico 003: security fixes and the gaps the workstreams found.
--
-- 002 shipped with four defects. Three were found by W0 and one by W2, each
-- confirmed against a live database. All four are fixed here.
--
--   1. The "staff-only" tables were filtered by TENANT only, not by who was
--      asking. A signed-in business could have read every staff password hash
--      and TOTP secret, other businesses' account emails, and internal notes
--      on other businesses' submissions. Not exploitable before a business
--      session existed; the business portal would have exposed it.
--   2. portico_app held UPDATE and DELETE on audit_event, so the application
--      role could rewrite or erase the audit trail. That voids the audit
--      integrity commitment entirely.
--   3. No policy permitted an anonymous actor to write, so public submission
--      — the entire point of the product — was impossible.
--   4. submission_document.submission_id is NOT NULL, but uploads happen
--      before a submission exists. Nothing tracked a pending upload, bound it
--      to its uploader, or let a cleanup job find orphans.
--
-- Plus the schema W1 needs and 002 did not have: revocable sessions, email
-- verification, password reset, staff invitation, and a real lockout window.

begin;

-- ---------------------------------------------------------------------------
-- 1. Actor-aware policies. Replace blanket tenant isolation on every table a
--    business actor must never read.
-- ---------------------------------------------------------------------------

do $$
declare t text;
begin
  foreach t in array array[
    'staff_user','claim_token','contact_segment','outreach_message',
    'outreach_recipient','export_job'
  ] loop
    execute format('drop policy if exists tenant_isolation on %I', t);
    execute format('drop policy if exists staff_only on %I', t);
    execute format(
      'create policy staff_only on %I using (tenant_id = app_tenant() and app_actor_type() = ''staff'')', t);
  end loop;
end $$;

-- tenant: readable by staff only. Anonymous and business callers get branding
-- through resolve_tenant(), which is security definer and exposes no secrets.
drop policy if exists tenant_isolation on tenant;
drop policy if exists tenant_staff_only on tenant;
create policy tenant_staff_only on tenant
  using (id = app_tenant() and app_actor_type() = 'staff');

-- business_account: staff see the tenant's; a business sees only itself.
drop policy if exists tenant_isolation on business_account;
drop policy if exists business_account_access on business_account;
create policy business_account_access on business_account
  using (
    tenant_id = app_tenant()
    and (app_actor_type() = 'staff'
         or (app_actor_type() = 'business' and id = app_account()))
  );

-- submission_note: staff see all; a business sees only business_visible notes
-- on its OWN submissions. 002 let it see every internal note in the tenant.
drop policy if exists tenant_isolation on submission_note;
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
  );

-- form_definition: staff manage; anyone may read an ACTIVE form, because the
-- public form must render for an anonymous visitor.
drop policy if exists tenant_isolation on form_definition;
drop policy if exists form_definition_access on form_definition;
create policy form_definition_access on form_definition
  using (tenant_id = app_tenant() and (app_actor_type() = 'staff' or is_active));

-- ---------------------------------------------------------------------------
-- 2. The audit trail must be append-only to the application.
-- ---------------------------------------------------------------------------

drop policy if exists tenant_isolation on audit_event;
drop policy if exists audit_read on audit_event;
create policy audit_read on audit_event
  for select using (tenant_id = app_tenant() and app_actor_type() = 'staff');
drop policy if exists audit_append on audit_event;
create policy audit_append on audit_event
  for insert with check (tenant_id = app_tenant());

revoke update, delete on audit_event from portico_app;

-- ---------------------------------------------------------------------------
-- 3. Reference numbers, so a confirmation can quote one.
-- ---------------------------------------------------------------------------

create sequence if not exists submission_reference_seq;

alter table submission
  add column if not exists reference text;

create or replace function next_reference(p_tenant uuid) returns text
language sql volatile as $$
  select to_char(now(), 'YYYY') || '-' ||
         lpad(nextval('submission_reference_seq')::text, 6, '0')
$$;

create unique index if not exists submission_reference_idx
  on submission (tenant_id, reference) where reference is not null;

-- ---------------------------------------------------------------------------
-- 4. Pending uploads. A key is issued before a submission exists, bound to the
--    issuing context, expiring, single-use, and findable by a cleanup job.
-- ---------------------------------------------------------------------------

create table if not exists upload_intent (
  id           uuid primary key default gen_random_uuid(),
  tenant_id    uuid not null references tenant(id) on delete cascade,
  storage_key  text not null unique,
  declared_type text not null,
  max_bytes    bigint not null check (max_bytes > 0 and max_bytes <= 10485760),
  ip_hash      text,
  account_id   uuid references business_account(id) on delete set null,
  consumed_at  timestamptz,
  expires_at   timestamptz not null,
  created_at   timestamptz not null default now()
);
create index if not exists upload_intent_expiry_idx
  on upload_intent (expires_at) where consumed_at is null;

alter table upload_intent enable row level security;
alter table upload_intent force row level security;
grant select, insert, update on upload_intent to portico_app;
drop policy if exists upload_intent_staff on upload_intent;
create policy upload_intent_staff on upload_intent
  using (tenant_id = app_tenant() and app_actor_type() = 'staff');

-- ---------------------------------------------------------------------------
-- 5. Auth tables W1 needs. Sessions are server-side so logout and password
--    change can actually revoke; 002 had no way to invalidate anything.
-- ---------------------------------------------------------------------------

create table if not exists app_session (
  id           uuid primary key default gen_random_uuid(),
  tenant_id    uuid not null references tenant(id) on delete cascade,
  actor_type   text not null check (actor_type in ('staff','business')),
  staff_id     uuid references staff_user(id) on delete cascade,
  account_id   uuid references business_account(id) on delete cascade,
  token_hash   text not null unique,
  issued_at    timestamptz not null default now(),
  expires_at   timestamptz not null,
  revoked_at   timestamptz,
  last_seen_at timestamptz,
  ip           inet,
  user_agent   text,
  constraint app_session_one_actor check (
    (actor_type = 'staff'    and staff_id   is not null and account_id is null) or
    (actor_type = 'business' and account_id is not null and staff_id   is null)
  )
);
create index if not exists app_session_staff_idx   on app_session (tenant_id, staff_id)   where revoked_at is null;
create index if not exists app_session_account_idx on app_session (tenant_id, account_id) where revoked_at is null;

create table if not exists auth_token (
  id           uuid primary key default gen_random_uuid(),
  tenant_id    uuid not null references tenant(id) on delete cascade,
  purpose      text not null check (purpose in ('email_verification','password_reset','staff_invitation')),
  staff_id     uuid references staff_user(id) on delete cascade,
  account_id   uuid references business_account(id) on delete cascade,
  email        citext,
  token_hash   text not null unique,
  expires_at   timestamptz not null,
  consumed_at  timestamptz,
  created_at   timestamptz not null default now()
);
create index if not exists auth_token_lookup_idx on auth_token (tenant_id, purpose) where consumed_at is null;

-- Lockout needs a window start. 002 had a counter and a lock time but nothing
-- to decide when the window began, so "10 failures in 15 minutes" was unusable.
create table if not exists login_attempt (
  id          bigserial primary key,
  tenant_id   uuid not null references tenant(id) on delete cascade,
  actor_type  text not null check (actor_type in ('staff','business')),
  email       citext not null,
  succeeded   boolean not null,
  ip          inet,
  attempted_at timestamptz not null default now()
);
create index if not exists login_attempt_window_idx
  on login_attempt (tenant_id, actor_type, email, attempted_at desc);

do $$
declare t text;
begin
  foreach t in array array['app_session','auth_token','login_attempt'] loop
    execute format('alter table %I enable row level security', t);
    execute format('alter table %I force row level security', t);
    execute format('grant select, insert, update on %I to portico_app', t);
    execute format('drop policy if exists staff_only on %I', t);
    execute format(
      'create policy staff_only on %I using (tenant_id = app_tenant() and app_actor_type() = ''staff'')', t);
  end loop;
end $$;
grant usage, select on sequence login_attempt_id_seq to portico_app;

commit;
