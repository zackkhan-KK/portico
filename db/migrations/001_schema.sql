-- Portico 001: core schema
-- Civic intake and program platform. Every table carries tenant_id; RLS depends on it.

create extension if not exists "pgcrypto";
create extension if not exists "citext";

create table if not exists tenant (
  id         uuid primary key default gen_random_uuid(),
  slug       text not null unique,
  name       text not null,
  config     jsonb not null default '{}'::jsonb,
  branding   jsonb not null default '{}'::jsonb,
  created_at timestamptz not null default now()
);

create table if not exists staff_user (
  id              uuid primary key default gen_random_uuid(),
  tenant_id       uuid not null references tenant(id) on delete cascade,
  email           citext not null,
  password_hash   text not null,
  display_name    text not null,
  role            text not null check (role in ('staff_viewer','staff_reviewer','staff_admin')),
  mfa_secret      text,
  mfa_enrolled_at timestamptz,
  status          text not null default 'active' check (status in ('active','suspended')),
  failed_logins   int  not null default 0,
  locked_until    timestamptz,
  last_login_at   timestamptz,
  created_at      timestamptz not null default now(),
  unique (tenant_id, email)
);

create table if not exists business_account (
  id                uuid primary key default gen_random_uuid(),
  tenant_id         uuid not null references tenant(id) on delete cascade,
  email             citext not null,
  password_hash     text,
  email_verified_at timestamptz,
  status            text not null default 'pending' check (status in ('pending','active','suspended')),
  failed_logins     int  not null default 0,
  locked_until      timestamptz,
  last_login_at     timestamptz,
  created_at        timestamptz not null default now(),
  unique (tenant_id, email)
);

create table if not exists business (
  id            uuid primary key default gen_random_uuid(),
  tenant_id     uuid not null references tenant(id) on delete cascade,
  account_id    uuid references business_account(id) on delete set null,
  legal_name    text not null,
  dba           text,
  business_type text,
  naics         text,
  contact_name  text,
  contact_email citext,
  contact_phone text,
  address_line1 text,
  address_line2 text,
  city          text,
  state         text,
  postal_code   text,
  website       text,
  status        text not null default 'active' check (status in ('active','inactive','closed')),
  source        text not null default 'portal' check (source in ('portal','migration','staff')),
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now()
);
create index if not exists business_tenant_name_idx    on business (tenant_id, legal_name);
create index if not exists business_tenant_account_idx on business (tenant_id, account_id);
create index if not exists business_tenant_created_idx on business (tenant_id, created_at desc);

create table if not exists claim_token (
  id          uuid primary key default gen_random_uuid(),
  tenant_id   uuid not null references tenant(id) on delete cascade,
  business_id uuid not null references business(id) on delete cascade,
  token_hash  text not null unique,
  expires_at  timestamptz not null,
  consumed_at timestamptz,
  created_at  timestamptz not null default now()
);
create index if not exists claim_token_business_idx on claim_token (tenant_id, business_id);

create table if not exists form_definition (
  id         uuid primary key default gen_random_uuid(),
  tenant_id  uuid not null references tenant(id) on delete cascade,
  key        text not null,
  version    int  not null,
  title      text not null,
  schema     jsonb not null,
  is_active  boolean not null default false,
  created_at timestamptz not null default now(),
  unique (tenant_id, key, version)
);
create unique index if not exists form_definition_one_active_idx
  on form_definition (tenant_id, key) where is_active;

create table if not exists submission (
  id                 uuid primary key default gen_random_uuid(),
  tenant_id          uuid not null references tenant(id) on delete cascade,
  business_id        uuid references business(id) on delete set null,
  form_definition_id uuid not null references form_definition(id),
  form_version       int  not null,
  data               jsonb not null,
  status             text not null default 'submitted'
                     check (status in ('submitted','in_review','needs_info','accepted','declined')),
  assigned_to        uuid references staff_user(id) on delete set null,
  submitter_email    citext,
  idempotency_key    text,
  submitted_at       timestamptz not null default now(),
  reviewed_at        timestamptz,
  reviewed_by        uuid references staff_user(id) on delete set null
);
create index if not exists submission_queue_idx    on submission (tenant_id, status, submitted_at desc);
create index if not exists submission_business_idx on submission (tenant_id, business_id);
create unique index if not exists submission_idem_idx on submission (tenant_id, idempotency_key)
  where idempotency_key is not null;

create table if not exists submission_note (
  id            uuid primary key default gen_random_uuid(),
  tenant_id     uuid not null references tenant(id) on delete cascade,
  submission_id uuid not null references submission(id) on delete cascade,
  author_id     uuid not null references staff_user(id),
  body          text not null,
  visibility    text not null default 'internal' check (visibility in ('internal','business_visible')),
  created_at    timestamptz not null default now()
);
create index if not exists submission_note_sub_idx on submission_note (tenant_id, submission_id);

create table if not exists submission_document (
  id            uuid primary key default gen_random_uuid(),
  tenant_id     uuid not null references tenant(id) on delete cascade,
  submission_id uuid not null references submission(id) on delete cascade,
  filename      text not null,
  content_type  text not null,
  byte_size     bigint not null check (byte_size > 0 and byte_size <= 10485760),
  storage_key   text not null unique,
  checksum      text not null,
  scan_status   text not null default 'pending' check (scan_status in ('pending','clean','infected','skipped')),
  uploaded_at   timestamptz not null default now()
);
create index if not exists submission_document_sub_idx on submission_document (tenant_id, submission_id);

create table if not exists audit_event (
  id          bigserial primary key,
  tenant_id   uuid not null references tenant(id) on delete cascade,
  actor_type  text not null check (actor_type in ('staff','business','system','platform')),
  actor_id    uuid,
  action      text not null,
  entity_type text not null,
  entity_id   uuid,
  before      jsonb,
  after       jsonb,
  ip          inet,
  user_agent  text,
  created_at  timestamptz not null default now()
);
create index if not exists audit_tenant_time_idx on audit_event (tenant_id, created_at desc);
create index if not exists audit_entity_idx      on audit_event (tenant_id, entity_type, entity_id);

create table if not exists contact_segment (
  id         uuid primary key default gen_random_uuid(),
  tenant_id  uuid not null references tenant(id) on delete cascade,
  name       text not null,
  filter     jsonb not null,
  created_by uuid references staff_user(id) on delete set null,
  created_at timestamptz not null default now()
);

create table if not exists outreach_message (
  id         uuid primary key default gen_random_uuid(),
  tenant_id  uuid not null references tenant(id) on delete cascade,
  segment_id uuid references contact_segment(id) on delete set null,
  subject    text not null,
  body       text not null,
  status     text not null default 'draft' check (status in ('draft','sending','sent','failed')),
  created_by uuid references staff_user(id) on delete set null,
  created_at timestamptz not null default now(),
  sent_at    timestamptz
);

create table if not exists outreach_recipient (
  id          uuid primary key default gen_random_uuid(),
  tenant_id   uuid not null references tenant(id) on delete cascade,
  message_id  uuid not null references outreach_message(id) on delete cascade,
  business_id uuid not null references business(id) on delete cascade,
  email       citext not null,
  status      text not null default 'queued' check (status in ('queued','sent','bounced','failed')),
  sent_at     timestamptz
);
create index if not exists outreach_recipient_msg_idx on outreach_recipient (tenant_id, message_id);

create table if not exists export_job (
  id           uuid primary key default gen_random_uuid(),
  tenant_id    uuid not null references tenant(id) on delete cascade,
  requested_by uuid not null references staff_user(id),
  scope        text not null check (scope in ('businesses','submissions','documents','full')),
  format       text not null check (format in ('csv','json','zip')),
  filter       jsonb,
  status       text not null default 'queued' check (status in ('queued','running','complete','failed')),
  storage_key  text,
  row_count    bigint,
  created_at   timestamptz not null default now(),
  completed_at timestamptz
);

-- updated_at maintained by trigger so no application code can forget it
create or replace function touch_updated_at() returns trigger
language plpgsql as $$
begin
  new.updated_at = now();
  return new;
end $$;

drop trigger if exists business_touch on business;
create trigger business_touch before update on business
  for each row execute function touch_updated_at();
