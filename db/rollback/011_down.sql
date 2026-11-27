-- Portico 011 DOWN. Executable, idempotent, run as a superuser (like 011 itself).
--
-- Puts public_submit and issue_upload_intent back to their pre-011 shapes (the seven- and four-argument
-- forms, three columns back, no payload binding, no version check), removes the five functions 011 added, takes
-- back the privileges and policies it gave portico_definer, and DROPS the columns it added.
--
-- What it deliberately does NOT do: it keeps the functions owned by portico_definer with search_path pinned. 008 is
-- still applied when 011 is rolled back; handing them to the migration role is 008's down file's job, and it
-- must run AFTER this one. (008_down needs the old signatures back, which is what this file restores.)
--
-- DATA LOSS: submission.payload_hash, upload_intent.filename and upload_intent.checksum are dropped with their
-- contents. submission_document keeps the file name and checksum already copied into it.
-- WARNING: re-opens the hole 011 closes: a reused idempotency key returns the first submission's reference whatever
-- the payload, and an unaudited path to a scan verdict no longer exists (nothing can leave 'pending').
--
-- ORDER (docs/reviews/role-grants-contract.md): 990_down, then THIS file, then 010_down, then 008_down; then re-run the previous 990 of each step
-- (for this file: db/rollback/990_before_011.sql). portico_scanner, a cluster-wide login role other databases may use, is NOT dropped; this file revokes
-- nothing from it because 990 does: it holds no table privilege and, after the previous 990, no EXECUTE.
-- Tested by db/tests/rollback_011_check.sh. Roll back 011 BEFORE 008.
begin;

do $r$
begin
  if not (select rolsuper from pg_roles where rolname = current_user) then
    raise exception '011 down must run as a superuser (current role: %)', current_user;
  end if;
end $r$;

-- 1. The functions 011 added.
drop function if exists set_document_scan_status(uuid, text, text);
drop function if exists delete_unconsumed_upload_keys(uuid, text[], interval);
drop function if exists known_storage_keys(uuid, text[]);
drop function if exists list_pending_documents(uuid, timestamptz, uuid);
drop function if exists delete_own_unconsumed_upload_keys(uuid, text[]);
drop function if exists record_upload_refusal(uuid, text, text);
drop function if exists list_tenants_with_pending();
drop index if exists upload_intent_quota_idx;
drop index if exists submission_document_pending_idx;
drop function if exists list_unconsumed_upload_keys(uuid, interval);
drop function if exists list_tenant_ids();

-- 2. The two changed functions, back to their old signatures. Dropped by the NEW signature, so a second run is a no-op.
drop function if exists public_submit(uuid, text, jsonb, jsonb, text[], text, inet, integer, text);
drop function if exists issue_upload_intent(uuid, text, bigint, text, text, text);

-- The two definitions below are the EXACT pre-011 ones (pg_get_functiondef of a database built from 001-010), so that rolling back to 009 and
-- comparing function bodies (rollback_010_check) finds byte-identical text. Regenerate them the same way if 004 to 010 ever change them.
CREATE OR REPLACE FUNCTION public.issue_upload_intent(p_tenant uuid, p_declared_type text, p_max_bytes bigint, p_ip_hash text)
 RETURNS TABLE(storage_key text, expires_at timestamp with time zone)
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog', 'public', 'pg_temp'
AS $function$
declare v_key text;
begin
  perform assert_session_tenant(p_tenant);
  perform assert_session_tenant(p_tenant);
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

  v_key := gen_random_uuid()::text || '/' || gen_random_uuid()::text;

  insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at)
  values (p_tenant, v_key, p_declared_type, p_max_bytes, p_ip_hash, now() + interval '24 hours');

  return query select v_key, (now() + interval '24 hours')::timestamptz;
end $function$;

CREATE OR REPLACE FUNCTION public.public_submit(p_tenant uuid, p_form_key text, p_data jsonb, p_business jsonb, p_storage_keys text[], p_idempotency_key text, p_ip inet DEFAULT NULL::inet)
 RETURNS TABLE(submission_id uuid, reference text, business_id uuid)
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog', 'public', 'pg_temp'
AS $function$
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
  perform assert_session_tenant(p_tenant);
  perform assert_session_tenant(p_tenant);
  if p_idempotency_key is not null then
    select s.id, s.reference, s.business_id into v_existing
    from submission s
    where s.tenant_id = p_tenant and s.idempotency_key = p_idempotency_key;
    if found then
      return query select v_existing.id, v_existing.reference, v_existing.business_id;
      return;
    end if;
  end if;

  select f.id, f.version into v_form
  from form_definition f
  where f.tenant_id = p_tenant and f.key = p_form_key and f.is_active;
  if not found then
    raise exception 'form_not_found' using errcode = '22023';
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
    submitter_email, idempotency_key, reference)
  values (p_tenant, v_business_id, v_form.id, v_form.version, p_data,
          v_email, p_idempotency_key, v_reference)
  returning id into v_submission;

  -- Attach only keys issued to THIS tenant, unconsumed and unexpired.
  if p_storage_keys is not null then
    foreach v_key in array p_storage_keys loop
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
      values (p_tenant, v_submission, v_key, v_intent.declared_type,
              v_intent.max_bytes, v_key, '', 'pending');
      update upload_intent set consumed_at = now() where id = v_intent.id;
    end loop;
  end if;

  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip)
  values (p_tenant, 'system', 'submission.created', 'submission', v_submission,
          jsonb_build_object('reference', v_reference, 'form', p_form_key), p_ip);

  return query select v_submission, v_reference, v_business_id;
end $function$;

do $r$
declare f regprocedure;
begin
  foreach f in array array[
    'issue_upload_intent(uuid, text, bigint, text)'::regprocedure,
    'public_submit(uuid, text, jsonb, jsonb, text[], text, inet)'::regprocedure
  ] loop
    execute format('alter function %s owner to portico_definer', f);
    execute format('revoke all on function %s from public', f);
    -- Who may execute what is 990's: re-run the PREVIOUS 990 (db/rollback/990_before_011.sql) after this file. Where there is NO 990 (the chain is
    -- being unwound to before 010), the request path gets the old signatures back, as 004 and 008 gave them.
    if to_regclass('public.role_execute_pin') is null and f in ('issue_upload_intent(uuid,text,bigint,text)'::regprocedure, 'public_submit(uuid,text,jsonb,jsonb,text[],text,inet)'::regprocedure) then
      execute format('grant execute on function %s to portico_app', f);
    end if;
  end loop;
end $r$;

-- 3. The privileges and policies 011 gave portico_definer.
drop policy if exists definer_delete on upload_intent;
drop policy if exists definer_select on submission_document;
drop policy if exists definer_update on submission_document;
revoke delete on upload_intent from portico_definer;
revoke update (scan_status) on submission_document from portico_definer;
revoke select on submission_document from portico_definer;

-- 3b. The scan_status triggers, their function, the checksum check on documents and the sweep index.
drop trigger if exists submission_document_scan_guard_ins on submission_document;
drop trigger if exists submission_document_scan_guard_upd on submission_document;
drop function if exists submission_document_scan_guard();
alter table submission_document drop constraint if exists submission_document_checksum_check;
drop index if exists upload_intent_sweep_idx;
create index if not exists upload_intent_expiry_idx on upload_intent (expires_at) where consumed_at is null;   -- 003's, which 011 dropped

-- 4. The columns (and with them their check constraints).
alter table submission    drop column if exists payload_hash;
alter table upload_intent drop column if exists filename;
alter table upload_intent drop column if exists checksum;

commit;
