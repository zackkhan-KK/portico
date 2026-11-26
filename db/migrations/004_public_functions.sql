-- Portico 004: the controlled paths for actors with no session.
--
-- An anonymous visitor must be able to read an active form and submit it, and
-- a claiming business must be able to bind itself to a record it does not yet
-- own. Neither can be done with table grants without opening the tables far
-- wider than is safe. Each is therefore one security-definer function with a
-- narrow signature, and anonymous callers get EXECUTE on those functions and
-- no table privileges at all.

begin;

-- ---------------------------------------------------------------------------
-- Anonymous: read one active form.
-- ---------------------------------------------------------------------------
create or replace function get_active_form(p_tenant uuid, p_key text)
returns table (id uuid, key text, version int, title text, schema jsonb)
language sql stable security definer set search_path = public as $$
  select f.id, f.key, f.version, f.title, f.schema
  from form_definition f
  where f.tenant_id = p_tenant and f.key = p_key and f.is_active
$$;

create or replace function list_active_forms(p_tenant uuid)
returns table (key text, version int, title text)
language sql stable security definer set search_path = public as $$
  select f.key, f.version, f.title
  from form_definition f
  where f.tenant_id = p_tenant and f.is_active
  order by f.title
$$;

-- ---------------------------------------------------------------------------
-- Anonymous: issue an upload target before a submission exists.
-- ---------------------------------------------------------------------------
create or replace function issue_upload_intent(
  p_tenant uuid, p_declared_type text, p_max_bytes bigint, p_ip_hash text)
returns table (storage_key text, expires_at timestamptz)
language plpgsql volatile security definer set search_path = public as $$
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
end $$;

-- ---------------------------------------------------------------------------
-- Anonymous: submit a form. Business, submission and documents in ONE
-- transaction. Idempotent on (tenant, idempotency_key) so a double submit
-- cannot create two registrations.
-- ---------------------------------------------------------------------------
create or replace function public_submit(
  p_tenant          uuid,
  p_form_key        text,
  p_data            jsonb,
  p_business        jsonb,
  p_storage_keys    text[],
  p_idempotency_key text,
  p_ip              inet default null)
returns table (submission_id uuid, reference text, business_id uuid)
language plpgsql volatile security definer set search_path = public as $$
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
end $$;

-- ---------------------------------------------------------------------------
-- Claim: bind an account to a record it does not yet own. Needed because the
-- business policy keys off account_id, so a migrated record is invisible to
-- the very business trying to claim it.
-- ---------------------------------------------------------------------------
create or replace function claim_business(
  p_tenant uuid, p_token_hash text, p_account_id uuid)
returns table (business_id uuid, legal_name text)
language plpgsql volatile security definer set search_path = public as $$
declare v_token record; v_biz record;
begin
  perform assert_session_tenant(p_tenant);
  perform assert_session_tenant(p_tenant);
  perform assert_session_tenant(p_tenant);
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
end $$;

-- Anonymous gets these functions and nothing else.
revoke all on function get_active_form(uuid, text)                       from public;
revoke all on function list_active_forms(uuid)                           from public;
revoke all on function issue_upload_intent(uuid, text, bigint, text)     from public;
revoke all on function public_submit(uuid, text, jsonb, jsonb, text[], text, inet) from public;
revoke all on function claim_business(uuid, text, uuid)                  from public;

grant execute on function get_active_form(uuid, text)                       to portico_app;
grant execute on function list_active_forms(uuid)                           to portico_app;
grant execute on function issue_upload_intent(uuid, text, bigint, text)     to portico_app;
grant execute on function public_submit(uuid, text, jsonb, jsonb, text[], text, inet) to portico_app;
grant execute on function claim_business(uuid, text, uuid)                  to portico_app;

commit;
