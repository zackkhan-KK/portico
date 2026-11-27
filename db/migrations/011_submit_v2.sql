-- Portico 011: public_submit v2, upload metadata, the stale-intent sweep, and the audited scan verdict.
-- (Contract: docs/reviews/migration-011-contract.md. Numbered 011 on the assumption that 010, W1.1b's, exists.)
--
--  1. IDEMPOTENCY BOUND TO ITS PAYLOAD. submission.payload_hash stores the SHA-256 the application computed
--     over (key, form, version, validated data, file checksums). A key used again with a different payload, or
--     against a different form, raises 'idempotency_conflict' (22023); an identical replay returns the original
--     reference. Before this, 004 returned the first submission's reference to ANY caller presenting the key.
--       - a stored hash that is NOT null must be matched EXACTLY: a replay that sends no hash is a conflict, so
--         leaving the claim out is not a way to read the original reference;
--       - a stored hash of NULL (a row from before 011, or one made by a caller that sent none) is accepted on a
--         replay whatever it presents. That is the one documented gap, and it closes itself: no 011-era row has a null
--         hash when the application made it.
--  2. FORM VERSION. public_submit takes the version the visitor saw. A stale one raises 'form_version_changed'
--     (22023) before anything is written. The argument is optional (null = no assertion) so older callers keep
--     working; the application always passes it. A REPLAY is answered before the version is looked at, but the version
--     is part of the hash the application computes: a replay after the form was bumped arrives with a different hash
--     and is a conflict (409), not the original reference.
--  3. UPLOAD METADATA. upload_intent gains filename (<= 255 characters) and checksum (64 lowercase hex);
--     issue_upload_intent takes both and public_submit copies them into submission_document
--     (filename = coalesce(intent.filename, storage_key), checksum = coalesce(intent.checksum, '')).
--  4. was_created. public_submit returns it as a fourth column, so the caller can delete a REPLAY's files at once.
--  5. THE SWEEP. list_tenant_ids() (the hourly sweep walks the tenants), list_unconsumed_upload_keys and
--     delete_unconsumed_upload_keys. An intent is eligible when it is unconsumed and expires_at <= now() - p_older_than
--     (0 for the sweep: expired; a NEGATIVE interval is refused, and so is a list of more than 1000 keys; a request cleans up its OWN keys with delete_own_unconsumed_upload_keys, at most 20). The delete removes
--     only eligible intents in the session tenant that are NAMED in the list, re-checking consumed_at, and returns the
--     keys it removed so the caller deletes their files only AFTER the rows are gone, and only those.
--  6. THE AUDITED SCAN VERDICT. set_document_scan_status(document, status, detail): pending -> clean | infected |
--     skipped and nothing else, enforced TWICE: here, and by a trigger on the table that even the migration role cannot
--     get past. Every call writes an audit row, rejected ones included. To keep that row, a rejection RETURNS an outcome
--     rather than raising (a raise rolls the whole transaction back, the audit row too): THE CALLER COMMITS, THEN RAISES
--     on any outcome but 'applied'. 'scan_failed' is the outcome for a scan that could not give a verdict (clamd
--     unreachable, timeout, size exceeded): the document stays pending and the reason is audited.
--  7. BORN PENDING. A trigger refuses an INSERT into submission_document by portico_app with any scan_status but pending
--     (009 let staff insert rows; a born-clean row would skip the scan). public_submit, which runs as the definer, is
--     the only writer the application has.
--
--  8. portico_scanner (NEW; docs/reviews/role-grants-contract.md). A NOLOGIN role (setup.sh grants LOGIN from
--     PORTICO_SCANNER_PASSWORD) with no table, column or sequence privilege. It is the ONLY role that executes the scan and
--     sweep functions: set_document_scan_status, list_pending_documents, list_tenant_ids, list_unconsumed_upload_keys,
--     delete_unconsumed_upload_keys and known_storage_keys. Only the scan and sweep WORKER holds its connection
--     (ConnectionStrings:Scanner); the request path (portico_app) cannot record a verdict. set_document_scan_status also
--     checks that the SESSION user is a member of portico_scanner, which set_config cannot forge; the actor check stays as a
--     tripwire. The request path keeps exactly one new function: delete_own_unconsumed_upload_keys, which removes only intents
--     INSERTED BY THE CALLING TRANSACTION (a refused request cleaning up after itself).
--     WHO MAY EXECUTE WHAT is not decided here: db/migrations/990_role_grants.sql pins every list. This file only revokes
--     EXECUTE from PUBLIC on what it creates (default-deny until 990 runs).
--
-- Definer rules from 008: owned by portico_definer, search_path pinned IN the definition, EXECUTE revoked from public
-- and granted by 990. New privileges for portico_definer, each tenant-bounded by a policy (policies are the
-- second wall; every function also checks the tenant itself):
--     upload_intent         DELETE                        (the sweep)
--     submission_document   SELECT, UPDATE (scan_status)  (the verdict)
-- No policy for portico_app changes: direct DML on these tables stays staff and business only, and 009's revoke of
-- UPDATE (scan_status) from portico_app stands.
--
-- PRE-FLIGHT, before applying 011 to a database that holds data. 011 adds CHECK constraints (added NOT VALID, then validated in their own transaction), and
-- validation raises if an existing row breaks one. Three of the four are on columns 011 itself adds (null on every existing row, so they cannot fail); the fourth is
-- on submission_document.checksum, which exists today (empty until now). Count the rows that would fail it, and fix them first; the count must be 0:
--     select count(*) from submission_document where checksum <> '' and checksum !~ '^[0-9a-f]{64}$';
--
-- RE-RUNNING. Additive and idempotent (columns, constraints, grants, policies); the two function signatures that
-- changed are dropped by their OLD signature, which is a no-op the second time.
-- ROLLBACK: db/rollback/011_down.sql, tested by db/tests/rollback_011_check.sh. It restores the 004 functions and the
-- 008 privilege matrix and DROPS the two new columns' data.
begin;

-- ---------------------------------------------------------------------------
-- portico_scanner: login-only, no table privilege of any kind, member of nothing. Same shape as portico_auth (010).
-- ---------------------------------------------------------------------------
do $r$
begin
  if not exists (select 1 from pg_roles where rolname = 'portico_scanner') then
    begin
      create role portico_scanner nologin nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
    exception when duplicate_object then
      null;   -- another database migrating at the same moment created it: the normalising block below handles it
    end;
  end if;
end $r$;
do $r$
begin
  if exists (select 1 from pg_roles where rolname = 'portico_scanner'
             and (rolsuper or rolbypassrls or rolcreaterole or rolcreatedb or rolreplication)) then
    alter role portico_scanner nosuperuser nobypassrls nocreaterole nocreatedb noreplication;
  end if;
end $r$;
do $r$
declare m record;
begin
  for m in select r.rolname from pg_auth_members am join pg_roles r on r.oid = am.roleid where am.member = 'portico_scanner'::regrole loop
    execute format('revoke %I from portico_scanner', m.rolname);
  end loop;
end $r$;
grant usage on schema public to portico_scanner;
revoke all on all tables    in schema public from portico_scanner;
revoke all on all sequences in schema public from portico_scanner;

-- ---------------------------------------------------------------------------
-- Columns and constraints
-- ---------------------------------------------------------------------------
alter table submission    add column if not exists payload_hash text;
alter table upload_intent add column if not exists filename     text;
alter table upload_intent add column if not exists checksum     text;

-- Added NOT VALID in THIS transaction and validated in the NEXT (the commit below ends the first): adding a check validated in one step holds an
-- ACCESS EXCLUSIVE lock on the table for the whole scan; NOT VALID takes only a brief lock, and VALIDATE then scans under SHARE UPDATE EXCLUSIVE,
-- which lets reads and writes go on. VALIDATE raises if an existing row breaks the rule. Both blocks skip what is already there (re-runnable).
do $r$
declare c record;
begin
  for c in select * from (values
      ('submission',          'submission_payload_hash_check',      'payload_hash is null or payload_hash ~ ''^[0-9a-f]{64}$'''),
      ('upload_intent',       'upload_intent_checksum_check',       'checksum is null or checksum ~ ''^[0-9a-f]{64}$'''),
      ('upload_intent',       'upload_intent_filename_check',       'filename is null or (char_length(filename) between 1 and 255)'),
      ('submission_document', 'submission_document_checksum_check', 'checksum = '''' or checksum ~ ''^[0-9a-f]{64}$''')
    ) as v(tbl, name, expr)
  loop
    if not exists (select 1 from pg_constraint where conname = c.name and conrelid = c.tbl::regclass) then
      execute format('alter table %I add constraint %I check (%s) not valid', c.tbl, c.name, c.expr);
    end if;
  end loop;
end $r$;
commit;
begin;
do $r$
declare c record;
begin
  for c in select conrelid::regclass::text as tbl, conname from pg_constraint
           where conname in ('submission_payload_hash_check', 'upload_intent_checksum_check', 'upload_intent_filename_check', 'submission_document_checksum_check')
             and not convalidated
  loop
    execute format('alter table %s validate constraint %I', c.tbl, c.conname);
  end loop;
end $r$;

-- upload_intent_expiry_idx (003) served nothing the application asks, and upload_intent_sweep_idx below replaces it for the one query that reads by expiry.
drop index if exists upload_intent_expiry_idx;

-- The sweep and its list read by expiry, per tenant, over unconsumed rows only.
create index if not exists upload_intent_sweep_idx on upload_intent (tenant_id, expires_at) where consumed_at is null;

-- The quota reads the tenant's uploads of the last 24 hours (all of them, consumed or not), newest first.
create index if not exists upload_intent_quota_idx on upload_intent (tenant_id, created_at) include (ip_hash, max_bytes);

-- ---------------------------------------------------------------------------
-- scan_status: born pending, and only ever pending -> a verdict (review items 3 and 4).
-- Plain (SECURITY INVOKER) trigger functions. The terminal-state trigger fires for EVERY role, the migration role included.
-- The born-pending trigger refuses portico_app only (current_user, so public_submit as the definer is unaffected), because
-- fixtures and migrations legitimately create documents in any state as the privileged role.
-- ---------------------------------------------------------------------------
create or replace function submission_document_scan_guard() returns trigger
language plpgsql set search_path = pg_catalog, public, pg_temp as $fn$
begin
  if tg_op = 'INSERT' then
    if new.scan_status <> 'pending' and current_user = 'portico_app' then
      raise exception 'scan_status_must_start_pending' using errcode = '42501';
    end if;
    return new;
  end if;
  if new.scan_status is distinct from old.scan_status
     and not (old.scan_status = 'pending' and new.scan_status in ('clean', 'infected', 'skipped')) then
    raise exception 'scan_status_transition_refused: % -> %', old.scan_status, new.scan_status;
  end if;
  return new;
end $fn$;

drop trigger if exists submission_document_scan_guard_ins on submission_document;
create trigger submission_document_scan_guard_ins before insert on submission_document
  for each row execute function submission_document_scan_guard();
drop trigger if exists submission_document_scan_guard_upd on submission_document;
create trigger submission_document_scan_guard_upd before update of scan_status on submission_document
  for each row execute function submission_document_scan_guard();

-- ---------------------------------------------------------------------------
-- Privileges and policies for the new definer work
-- ---------------------------------------------------------------------------
grant delete on upload_intent to portico_definer;                          -- the sweep
grant select on submission_document to portico_definer;                    -- set_document_scan_status reads the status
grant update (scan_status) on submission_document to portico_definer;      -- ...and sets it, and nothing else

do $r$
declare
  p record;
  t constant text := 'tenant_id = app_tenant()';
begin
  for p in
    select * from (values
      ('upload_intent',       'delete', t,    null),
      ('submission_document', 'select', t,    null),
      ('submission_document', 'update', t,    t)
    ) as v(tbl, cmd, using_expr, check_expr)
  loop
    if exists (select 1 from pg_policies where schemaname = 'public' and tablename = p.tbl and policyname = 'definer_' || p.cmd
                 and (cmd <> upper(p.cmd) or permissive <> 'PERMISSIVE')) then
      raise exception 'policy % on % exists with a different command or kind; drop it and re-run', 'definer_' || p.cmd, p.tbl;
    end if;
    if exists (select 1 from pg_policies where schemaname = 'public' and tablename = p.tbl and policyname = 'definer_' || p.cmd) then
      execute format('alter policy %I on %I to portico_definer using (%s)%s', 'definer_' || p.cmd, p.tbl, p.using_expr,
                     case when p.check_expr is null then '' else ' with check (' || p.check_expr || ')' end);
    else
      execute format('create policy %I on %I for %s to portico_definer using (%s)%s', 'definer_' || p.cmd, p.tbl, p.cmd, p.using_expr,
                     case when p.check_expr is null then '' else ' with check (' || p.check_expr || ')' end);
    end if;
  end loop;
end $r$;

-- ---------------------------------------------------------------------------
-- issue_upload_intent v2 (six arguments). The old four-argument form is dropped so nothing can reach it.
-- ---------------------------------------------------------------------------
drop function if exists issue_upload_intent(uuid, text, bigint, text);

create or replace function issue_upload_intent(
  p_tenant uuid, p_declared_type text, p_max_bytes bigint, p_ip_hash text,
  p_filename text default null, p_sha256 text default null)
returns table (storage_key text, expires_at timestamptz)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp
  set lock_timeout = '3s'      -- the 008 pattern: a request waits for the tenant lock at most 3 seconds (55P03), never for ever
as $fn$
declare
  v_key text;
  v_n bigint;
  v_bytes numeric;
  v_src_n bigint;
  v_src_bytes numeric;
begin
  perform assert_session_tenant(p_tenant);
  if p_declared_type not in (
    'application/pdf','image/jpeg','image/png',
    'application/vnd.openxmlformats-officedocument.wordprocessingml.document')
  then
    raise exception 'content_type_not_allowed' using errcode = '22023';
  end if;
  if p_max_bytes is null or p_max_bytes <= 0 or p_max_bytes > 10485760 then
    raise exception 'size_out_of_range' using errcode = '22023';
  end if;
  if p_filename is not null and char_length(p_filename) not between 1 and 255 then
    raise exception 'filename_invalid' using errcode = '22023';
  end if;
  if p_sha256 is not null and p_sha256 !~ '^[0-9a-f]{64}$' then
    raise exception 'checksum_invalid' using errcode = '22023';
  end if;

  -- QUOTA (W2.2 round 2, security 3; round 4, security 2 and 3). What it counts is COMMITTED UPLOADS: every upload_intent row of the source (or the
  -- tenant) created inside the window, consumed or not. A real submission issues its intents and consumes them in ONE transaction, so rows that
  -- are still unconsumed after commit are only the rare crashed request; counting only those (rounds 2 and 3) counted nothing a visitor produces.
  --   * COUNTS are over the last HOUR (created_at). Per source (ip_hash, when the caller knows it): 50 uploads. Per tenant, whoever it is: 2000.
  --   * BYTES are over the last 24 HOURS (created_at; the same life an unswept intent has). Per source: 200 MiB. Per tenant: 5 GiB.
  --   So disk growth is bounded to about 5 GiB per tenant per 24 hours and 200 MiB per source per 24 hours; it is NOT a bound on what a tenant holds
  --   in total (consumed documents stay until a retention policy removes them), and it is a backstop, not a rate limiter (docs/PILOT-READINESS.md).
  --   A refused or abandoned request leaves nothing behind (the savepoint rolls its intents away, or delete_own_unconsumed_upload_keys removes them),
  --   so only uploads that were really accepted use up the quota.
  --   THE RACE: two requests that both count 49 and both insert would make 51. A per-tenant transaction advisory lock serialises the count and the
  --   insert. The lock is released at COMMIT or ROLLBACK of the request's transaction, which is AFTER this function returns: it is held through the
  --   request's remaining intents, the file renames, public_submit and the commit. So the application stages every file BEFORE the first intent, and
  --   this function waits for the lock at most 3 seconds (lock_timeout above; 55P03, answered to the visitor as "try again later") instead of
  --   queueing behind the others without limit. A concurrent test (QuotaRaceTests) proves exactly one of N wins the last slot.
  --   This is the database's backstop. The request rate limiter in front of it (W1.1b) and a concurrency cap on POST /register are required before
  --   public exposure (docs/PILOT-READINESS.md).
  perform pg_advisory_xact_lock(hashtextextended('portico.upload_quota:' || p_tenant::text, 0));
  -- ONE aggregate over the tenant's last 24 hours (answered from upload_intent_quota_idx alone: tenant_id, created_at, and ip_hash and max_bytes INCLUDEd), with FILTERs for the
  -- hour and for the source. Each refusal carries a HINT naming the cap that was hit (source_count_1h, source_bytes_24h, tenant_count_1h, tenant_bytes_24h), so the application can
  -- tell the visitor the truth about when to come back (an hour, or a day) and audit which cap it was.
  select count(*)                       filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash and u.created_at > now() - interval '1 hour'),
         coalesce(sum(u.max_bytes)      filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash), 0),
         count(*)                       filter (where u.created_at > now() - interval '1 hour'),
         coalesce(sum(u.max_bytes), 0)
    into v_src_n, v_src_bytes, v_n, v_bytes
  from upload_intent u
  where u.tenant_id = p_tenant and u.created_at > now() - interval '24 hours';
  -- 54000 (program_limit_exceeded), NOT an SQLSTATE of class 53: Npgsql reads class 53 as transient and ends the transaction, which would take the
  -- caller's savepoint rollback with it. The application matches this SQLSTATE AND this message, so another 54000 is never mistaken for it.
  if p_ip_hash is not null and v_src_n >= 50 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'source_count_1h'; end if;
  if p_ip_hash is not null and v_src_bytes + p_max_bytes > 209715200 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'source_bytes_24h'; end if;
  if v_n >= 2000 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'tenant_count_1h'; end if;
  if v_bytes + p_max_bytes > 5368709120 then raise exception 'upload_quota_exceeded' using errcode = '54000', hint = 'tenant_bytes_24h'; end if;

  v_key := gen_random_uuid()::text || '/' || gen_random_uuid()::text;

  insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, filename, checksum, expires_at)
  values (p_tenant, v_key, p_declared_type, p_max_bytes, p_ip_hash, p_filename, p_sha256, now() + interval '24 hours');

  return query select v_key, (now() + interval '24 hours')::timestamptz;
end $fn$;

alter function issue_upload_intent(uuid, text, bigint, text, text, text) owner to portico_definer;
revoke all on function issue_upload_intent(uuid, text, bigint, text, text, text) from public;

-- ---------------------------------------------------------------------------
-- public_submit v2 (nine arguments, four columns back).
-- ---------------------------------------------------------------------------
drop function if exists public_submit(uuid, text, jsonb, jsonb, text[], text, inet);

create or replace function public_submit(
  p_tenant          uuid,
  p_form_key        text,
  p_data            jsonb,
  p_business        jsonb,
  p_storage_keys    text[],
  p_idempotency_key text,
  p_ip              inet default null,
  p_form_version    integer default null,
  p_payload_hash    text default null)
returns table (submission_id uuid, reference text, business_id uuid, was_created boolean)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_form        record;
  v_business_id uuid;
  v_submission  uuid;
  v_reference   text;
  v_existing    record;
  v_key         text;
  v_intent      record;
  v_email       citext;
begin
  perform assert_session_tenant(p_tenant);

  if p_payload_hash is not null and p_payload_hash !~ '^[0-9a-f]{64}$' then
    raise exception 'payload_hash_invalid' using errcode = '22023';
  end if;
  -- A submission carries at most 20 files, whatever its form allows: the application's own limit is 5, and this stops a caller from handing the
  -- function a list of thousands of keys to lock one by one.
  if p_storage_keys is not null and cardinality(p_storage_keys) > 20 then
    raise exception 'too_many_files' using errcode = '22023';
  end if;

  -- A key already used in this tenant: answer from the stored row, or refuse if the claim differs.
  if p_idempotency_key is not null then
    select s.id, s.reference, s.business_id, s.payload_hash, f.key as form_key into v_existing
    from submission s join form_definition f on f.id = s.form_definition_id
    where s.tenant_id = p_tenant and s.idempotency_key = p_idempotency_key;
    if found then
      -- A stored hash must be matched exactly (a replay that sends none is a conflict); a stored NULL (pre-011) is accepted.
      if v_existing.form_key is distinct from p_form_key
         or (v_existing.payload_hash is not null and p_payload_hash is distinct from v_existing.payload_hash) then
        raise exception 'idempotency_conflict' using errcode = '22023';
      end if;
      return query select v_existing.id, v_existing.reference, v_existing.business_id, false;
      return;
    end if;
  end if;

  select f.id, f.version into v_form
  from form_definition f
  where f.tenant_id = p_tenant and f.key = p_form_key and f.is_active;
  if not found then
    raise exception 'form_not_found' using errcode = '22023';
  end if;
  if p_form_version is not null and p_form_version <> v_form.version then
    raise exception 'form_version_changed' using errcode = '22023';
  end if;

  v_email := nullif(p_business->>'contact_email', '')::citext;

  -- Match an existing unclaimed record on email and legal name, else create.
  -- Never match a record that already has an owner: a stranger must not be
  -- able to attach a submission to a claimed business.
  if v_email is not null then
    select b.id into v_business_id
    from business b
    where b.tenant_id = p_tenant
      and b.contact_email = v_email
      and lower(b.legal_name) = lower(p_business->>'legal_name')
      and b.account_id is null
    limit 1;
  end if;

  if v_business_id is null then
    insert into business (
      tenant_id, legal_name, dba, business_type, contact_name, contact_email,
      contact_phone, address_line1, address_line2, city, state, postal_code,
      website, source)
    values (
      p_tenant,
      nullif(p_business->>'legal_name',''),
      nullif(p_business->>'dba',''),
      nullif(p_business->>'business_type',''),
      nullif(p_business->>'contact_name',''),
      v_email,
      nullif(p_business->>'contact_phone',''),
      nullif(p_business->>'address_line1',''),
      nullif(p_business->>'address_line2',''),
      nullif(p_business->>'city',''),
      nullif(p_business->>'state',''),
      nullif(p_business->>'postal_code',''),
      nullif(p_business->>'website',''),
      'portal')
    returning id into v_business_id;
  end if;

  v_reference := next_reference(p_tenant);

  insert into submission (
    tenant_id, business_id, form_definition_id, form_version, data,
    submitter_email, idempotency_key, reference, payload_hash)
  values (p_tenant, v_business_id, v_form.id, v_form.version, p_data,
          v_email, p_idempotency_key, v_reference, p_payload_hash)
  returning id into v_submission;

  -- Attach only keys issued to THIS tenant, unconsumed and unexpired.
  if p_storage_keys is not null then
    -- Locked in KEY ORDER: two requests naming the same keys in opposite orders would otherwise deadlock on the row locks.
    foreach v_key in array (select coalesce(array_agg(k order by k), array[]::text[]) from unnest(p_storage_keys) as k) loop
      select * into v_intent from upload_intent u
      where u.tenant_id = p_tenant and u.storage_key = v_key
        and u.consumed_at is null and u.expires_at > now()
      for update;
      if not found then
        raise exception 'upload_key_invalid' using errcode = '22023';
      end if;
      insert into submission_document (
        tenant_id, submission_id, filename, content_type, byte_size,
        storage_key, checksum, scan_status)
      values (p_tenant, v_submission, coalesce(v_intent.filename, v_key), v_intent.declared_type, v_intent.max_bytes,
              v_key, coalesce(v_intent.checksum, ''), 'pending');
      update upload_intent set consumed_at = now() where id = v_intent.id;
    end loop;
  end if;

  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip)
  values (p_tenant, 'system', 'submission.created', 'submission', v_submission,
          jsonb_build_object('reference', v_reference, 'form', p_form_key), p_ip);

  return query select v_submission, v_reference, v_business_id, true;
end $fn$;

alter function public_submit(uuid, text, jsonb, jsonb, text[], text, inet, integer, text) owner to portico_definer;
revoke all on function public_submit(uuid, text, jsonb, jsonb, text[], text, inet, integer, text) from public;

-- ---------------------------------------------------------------------------
-- The sweep
-- ---------------------------------------------------------------------------
-- The hourly sweep runs outside any request, so it must find the tenants itself. This reads tenant.id through the
-- definer's existing tenant policy, which admits every row while the session has NO tenant (resolve_tenant's
-- bootstrap); it returns ids only.
create or replace function list_tenant_ids()
returns table (tenant_id uuid)
language sql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
  select t.id from tenant t order by t.id
$fn$;

create or replace function list_unconsumed_upload_keys(p_tenant uuid, p_older_than interval)
returns table (storage_key text)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  if p_older_than is null or p_older_than < interval '0' then raise exception 'invalid_interval' using errcode = '22023'; end if;   -- never list what has not expired
  return query
    select u.storage_key from upload_intent u
    where u.tenant_id = p_tenant and u.consumed_at is null and u.expires_at <= now() - p_older_than
    order by u.expires_at, u.storage_key
    limit 1000;
end $fn$;

create or replace function delete_unconsumed_upload_keys(p_tenant uuid, p_keys text[], p_older_than interval)
returns table (storage_key text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  if p_older_than is null or p_older_than < interval '0' then raise exception 'invalid_interval' using errcode = '22023'; end if;   -- never remove what has not expired
  if cardinality(p_keys) > 1000 then raise exception 'too_many_keys' using errcode = '22023'; end if;                                 -- the sweep lists at most 1000
  return query
    delete from upload_intent u
    where u.tenant_id = p_tenant
      and u.storage_key = any(p_keys)
      and u.consumed_at is null
      and u.expires_at <= now() - p_older_than
    returning u.storage_key;
end $fn$;

-- Which of these storage keys does the database still know about, as an intent OR as a document? The reconcile pass (W2.2 round 2, security 5)
-- asks this about the files it finds on disk, and removes only a file that NEITHER names. It tells the caller nothing about any key it
-- did not ask about, and nothing outside the session tenant.
create or replace function known_storage_keys(p_tenant uuid, p_keys text[])
returns table (storage_key text)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  if cardinality(p_keys) > 1000 then raise exception 'too_many_keys' using errcode = '22023'; end if;                                 -- the reconcile pass asks in batches of at most 1000
  return query
    select u.storage_key from upload_intent u where u.tenant_id = p_tenant and u.storage_key = any(p_keys)
    union
    select d.storage_key from submission_document d where d.tenant_id = p_tenant and d.storage_key = any(p_keys);
end $fn$;

-- ---------------------------------------------------------------------------
-- The audited scan verdict
-- ---------------------------------------------------------------------------
create or replace function set_document_scan_status(p_document_id uuid, p_status text, p_detail text default null)
returns table (outcome text, status text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_tenant    uuid := app_tenant();
  v_requested text := left(p_status, 32);
  v_doc       record;
  v_outcome   text;
  v_now       text;
begin
  -- The wall: the LOGIN role of this connection is portico_scanner (or a member). set_config cannot change session_user, so a request
  -- that has been talked into any actor cannot record a verdict. The actor check below stays as a tripwire.
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  if v_tenant is null then
    raise exception 'tenant_required' using errcode = '42501';
  end if;

  select d.id, d.scan_status into v_doc
  from submission_document d
  where d.id = p_document_id and d.tenant_id = v_tenant
  for update;

  if app_actor_type() = 'business' then
    v_outcome := 'rejected_actor';
  elsif v_requested is null or v_requested not in ('clean', 'infected', 'skipped', 'scan_failed') then
    v_outcome := 'rejected_invalid_status';
  elsif v_doc.id is null then
    v_outcome := 'not_found';
  elsif v_doc.scan_status <> 'pending' then
    v_outcome := 'rejected_terminal';
  elsif v_requested = 'scan_failed' then
    v_outcome := 'scan_failed';                 -- no verdict: the document stays pending, the reason is audited
  else
    update submission_document set scan_status = v_requested where id = v_doc.id and tenant_id = v_tenant;
    v_outcome := 'applied';
  end if;

  v_now := case when v_outcome = 'applied' then v_requested else v_doc.scan_status end;

  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)
  values (v_tenant, 'system',
          case v_outcome when 'applied' then 'document.scan_status_set'
                         when 'scan_failed' then 'document.scan_failed'
                         else 'document.scan_status_rejected' end,
          'submission_document', p_document_id,
          jsonb_strip_nulls(jsonb_build_object(
            'requested', v_requested, 'outcome', v_outcome, 'from', v_doc.scan_status,
            'caller_actor_type', nullif(app_actor_type(), 'none'), 'detail', left(p_detail, 500))));

  return query select v_outcome, v_now;
end $fn$;

-- The scan worker's queue: the documents of the session tenant still waiting for a verdict, oldest first, with what the worker needs to
-- find and read the file and to check it is the file that was uploaded (the SHA-256 stored at upload). Executable by portico_scanner only (990), and it checks that itself.
-- PAGED BY A KEYSET: a page is at most 200 rows; the next page starts after the (uploaded_at, id) of the last row the caller saw. The worker skips the documents
-- that failed a moment ago and asks for the next page, so a page full of documents that clamd cannot scan (an outage) never hides the newer ones behind it.
create or replace function list_pending_documents(p_tenant uuid, p_after_uploaded_at timestamptz default null, p_after_id uuid default null)
returns table (id uuid, storage_key text, byte_size bigint, checksum text, uploaded_at timestamptz)
language plpgsql stable security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  perform assert_session_tenant(p_tenant);
  return query
    select d.id, d.storage_key, d.byte_size, d.checksum, d.uploaded_at
    from submission_document d
    where d.tenant_id = p_tenant and d.scan_status = 'pending'
      and (p_after_uploaded_at is null or (d.uploaded_at, d.id) > (p_after_uploaded_at, coalesce(p_after_id, '00000000-0000-0000-0000-000000000000'::uuid)))
    order by d.uploaded_at, d.id
    limit 200;
end $fn$;

-- The pending documents of a tenant, in the order the queue reads them (the only query that reads submission_document by scan_status).
create index if not exists submission_document_pending_idx on submission_document (tenant_id, uploaded_at, id) where scan_status = 'pending';

-- A refused request (a replay, a conflict, a stale form) removes the intents IT JUST ISSUED. Only rows inserted by the calling
-- transaction qualify (created_at = now(), and now() is the transaction's start), so it can never touch an older intent, a consumed one, or another request's.
-- This is the request path's own cleanup; the sweep's delete_unconsumed_upload_keys belongs to portico_scanner.
create or replace function delete_own_unconsumed_upload_keys(p_tenant uuid, p_keys text[])
returns table (storage_key text)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  if cardinality(p_keys) > 20 then raise exception 'too_many_keys' using errcode = '22023'; end if;   -- a submission names at most 20 files
  return query
    delete from upload_intent u
    where u.tenant_id = p_tenant
      and u.storage_key = any(p_keys)
      and u.consumed_at is null
      and u.created_at = now()                      -- now() is the TRANSACTION's start: only rows this transaction inserted
    returning u.storage_key;
end $fn$;

-- A refused upload (a quota cap, or a wait for the tenant lock that ran out) is audited: who (the hashed source), which cap, which tenant. The request path calls this AFTER it
-- has rolled the refused request back (a row written inside the refused request would go with it). The function writes every row it is asked for; the APPLICATION asks at most
-- once per source and reason per ten minutes (RefusalAuditLimiter), so a flood of refusals does not become a flood of audit rows. (The definer cannot read audit_event, so the
-- database could not de-duplicate without a new privilege.)
create or replace function record_upload_refusal(p_tenant uuid, p_reason text, p_ip_hash text)
returns void
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
begin
  perform assert_session_tenant(p_tenant);
  if p_reason is null or p_reason not in ('source_count_1h', 'source_bytes_24h', 'tenant_count_1h', 'tenant_bytes_24h', 'lock_timeout') then
    raise exception 'reason_invalid' using errcode = '22023';
  end if;
  insert into audit_event (tenant_id, actor_type, action, entity_type, after)
  values (p_tenant, 'system', 'upload.refused', 'upload_intent', jsonb_strip_nulls(jsonb_build_object('reason', p_reason, 'ip_hash', left(p_ip_hash, 64))));
end $fn$;

-- The tenants that have documents waiting for a scan, in one call: the scan worker asks this instead of walking every tenant. It collects the tenants first (under the
-- caller's own tenant setting: with none, every tenant), then looks at each through the partial pending index with that tenant set, and gives the setting back as it found it.
create or replace function list_tenants_with_pending()
returns table (tenant_id uuid)
language plpgsql volatile security definer set search_path = pg_catalog, public, pg_temp as $fn$
declare
  v_prev text := coalesce(current_setting('app.tenant_id', true), '');
  v_ids uuid[];
  v_t uuid;
begin
  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  select coalesce(array_agg(t.id order by t.id), '{}') into v_ids from tenant t;
  foreach v_t in array v_ids loop
    perform set_config('app.tenant_id', v_t::text, true);
    if exists (select 1 from submission_document d where d.tenant_id = v_t and d.scan_status = 'pending') then
      tenant_id := v_t;
      return next;
    end if;
  end loop;
  perform set_config('app.tenant_id', v_prev, true);
end $fn$;

-- ---------------------------------------------------------------------------
-- Owners for the new functions: portico_definer owns, PUBLIC does not execute. WHO executes is pinned in 990.
-- ---------------------------------------------------------------------------
do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'list_tenant_ids()'::regprocedure,
    'list_unconsumed_upload_keys(uuid, interval)'::regprocedure,
    'delete_unconsumed_upload_keys(uuid, text[], interval)'::regprocedure,
    'known_storage_keys(uuid, text[])'::regprocedure,
    'list_pending_documents(uuid,timestamptz,uuid)'::regprocedure,
    'delete_own_unconsumed_upload_keys(uuid, text[])'::regprocedure,
    'record_upload_refusal(uuid, text, text)'::regprocedure,
    'list_tenants_with_pending()'::regprocedure,
    'set_document_scan_status(uuid, text, text)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('revoke all on function %s from public', f);
  end loop;
end $r$;

commit;
