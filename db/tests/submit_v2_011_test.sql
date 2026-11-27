-- Proves 011: public_submit v2 (idempotency bound to its payload, a stale form version refused, was_created),
-- upload metadata (file name and SHA-256 kept), the stale-intent sweep, and the audited scan verdict.
--
-- Written red first against 001-009: every assertion below fails there, because none of it exists.
--
-- Everything runs as portico_app with the session context set the way the application sets it
-- (tenant from the host, actor empty for a public visitor). State is verified as the superuser after any
-- refused call: refused means unchanged. Self-seeding under a unique slug, pre-cleaned, removed at the end.
--
-- The ONE deliberate departure from the contract's wording is [F]: a rejected scan verdict cannot both raise
-- AND leave its audit row (a raise rolls the transaction back, the audit row with it). The contract wants the
-- audit row on every call, so set_document_scan_status returns an outcome instead of raising, and the
-- application raises on any outcome but 'applied'. The suite pins the outcomes.
\set ON_ERROR_STOP on

do $pre$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 's011\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $pre$;

-- The scan and sweep functions check session_user (portico_scanner), which SET ROLE does not change. So acting as the scanner is
-- SET SESSION AUTHORIZATION, and every return to the privileged role resets it first.
\set to_priv    'reset session authorization; reset role;'
\set to_scanner 'reset session authorization; reset role; set session authorization portico_scanner;'
\set to_app     'reset session authorization; reset role; set role portico_app;'

create or replace function s011_eq(actual bigint, expected bigint, label text) returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then raise exception 'FAIL % : expected %, got %', label, expected, actual; end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function s011_true(cond boolean, label text) returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function s011_text(actual text, expected text, label text) returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then raise exception 'FAIL % : expected [%], got [%]', label, expected, actual; end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function s011_like(actual text, expected_like text, label text) returns void language plpgsql as $fn$
begin
  if actual is null or actual not like expected_like then raise exception 'FAIL % : expected like [%], got [%]', label, expected_like, actual; end if;
  raise notice 'pass  %', label;
end $fn$;

-- Runs a statement and reports 'ok' or 'err=<sqlstate>: <message>', as whoever calls it.
create or replace function s011_run(q text) returns text language plpgsql as $fn$
begin
  execute q;
  return 'ok';
exception when others then
  return 'err=' || sqlstate || ': ' || sqlerrm;
end $fn$;

delete from tenant where slug like 's011-%';

select 's011-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'Tenant A'), (:'slug' || '-b', 'Tenant B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset
insert into form_definition (tenant_id, key, version, title, is_active, schema) values
  (:'ta', 'f1', 3, 'Form One', true, '{"sections":[]}'),
  (:'ta', 'f2', 1, 'Form Two', true, '{"sections":[]}'),
  (:'tb', 'f1', 1, 'Form One B', true, '{"sections":[]}');
select set_config('t11.ta', :'ta', false), set_config('t11.tb', :'tb', false);

-- ===========================================================================
-- [A] Structure (privileged)
-- ===========================================================================
select s011_true(exists (select 1 from information_schema.columns where table_name = 'submission' and column_name = 'payload_hash'),
  '[A1] submission.payload_hash exists');
select s011_true((select count(*) from information_schema.columns where table_name = 'upload_intent' and column_name in ('filename', 'checksum')) = 2,
  '[A2] upload_intent.filename and checksum exist');

select s011_true(exists (select 1 from pg_proc where oid = to_regprocedure('issue_upload_intent(uuid,text,bigint,text,text,text)')),
  '[A3] issue_upload_intent has the six-argument form');
select s011_true(to_regprocedure('issue_upload_intent(uuid,text,bigint,text)') is null,
  '[A3] and the old four-argument form is gone, so no caller can skip the new arguments by accident');
select s011_true(exists (select 1 from pg_proc where oid = to_regprocedure('public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)')),
  '[A4] public_submit has the nine-argument form');
select s011_true(to_regprocedure('public_submit(uuid,text,jsonb,jsonb,text[],text,inet)') is null,
  '[A4] and the old seven-argument form is gone');

with expected(sig) as (values
  ('issue_upload_intent(uuid,text,bigint,text,text,text)'),
  ('public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)'),
  ('list_tenant_ids()'),
  ('list_unconsumed_upload_keys(uuid,interval)'),
  ('delete_unconsumed_upload_keys(uuid,text[],interval)'),
  ('known_storage_keys(uuid,text[])'),
 ('list_pending_documents(uuid,timestamp with time zone,uuid)'),
 ('delete_own_unconsumed_upload_keys(uuid,text[])'),
  ('set_document_scan_status(uuid,text,text)'),
  ('record_upload_refusal(uuid,text,text)'),
  ('list_tenants_with_pending()'))
select s011_true(
  (select count(*) from expected e join pg_proc p on p.oid = to_regprocedure(e.sig)
    where p.prosecdef
      and pg_get_userbyid(p.proowner) = 'portico_definer'
      and p.proconfig @> array['search_path=pg_catalog, public, pg_temp']
      and not has_function_privilege('public', p.oid, 'execute')) = 11,
  '[A5] all eleven functions are security definer, owned by portico_definer, search_path pinned, not executable by PUBLIC');
select s011_true(
  (select count(*) from pg_proc p where p.oid in (to_regprocedure('issue_upload_intent(uuid,text,bigint,text,text,text)'),
         to_regprocedure('public_submit(uuid,text,jsonb,jsonb,text[],text,inet,integer,text)'), to_regprocedure('delete_own_unconsumed_upload_keys(uuid,text[])'),
         to_regprocedure('record_upload_refusal(uuid,text,text)'))
     and has_function_privilege('portico_app', p.oid, 'execute') and not has_function_privilege('portico_scanner', p.oid, 'execute')) = 4,
  '[A6] the request path (portico_app) executes the four functions a request calls, and the scanner does not');
select s011_true(
  (select count(*) from pg_proc p where p.oid in (to_regprocedure('list_tenant_ids()'), to_regprocedure('list_unconsumed_upload_keys(uuid,interval)'),
         to_regprocedure('delete_unconsumed_upload_keys(uuid,text[],interval)'), to_regprocedure('known_storage_keys(uuid,text[])'),
         to_regprocedure('list_pending_documents(uuid,timestamp with time zone,uuid)'), to_regprocedure('set_document_scan_status(uuid,text,text)'),
         to_regprocedure('list_tenants_with_pending()'))
     and has_function_privilege('portico_scanner', p.oid, 'execute') and not has_function_privilege('portico_app', p.oid, 'execute')) = 7,
  '[A6] the scan and sweep functions are executable by portico_scanner ONLY: the request path cannot record a verdict or run the sweep');
select s011_true(
  (select not rolsuper and not rolbypassrls and not rolcreaterole and not rolcreatedb and not rolreplication from pg_roles where rolname = 'portico_scanner')
  and not exists (select 1 from pg_auth_members where member = 'portico_scanner'::regrole),
  '[A7] portico_scanner is unprivileged and a member of no role');
select s011_eq((select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace
                where n.nspname = 'public' and c.relkind in ('r','v','m','p','f')
                  and (has_table_privilege('portico_scanner', c.oid, 'select, insert, update, delete, truncate, references, trigger')
                       or has_any_column_privilege('portico_scanner', c.oid, 'select, insert, update, references'))), 0,
  '[A7] and it holds no table, view or column privilege of any kind: it reaches data only through the functions');

-- ===========================================================================
-- Fixture documents for the scan-verdict and sweep sections (privileged)
-- ===========================================================================
reset role;

set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);

-- ===========================================================================
-- [B] Idempotency is bound to its payload
-- ===========================================================================
select storage_key as k1 from issue_upload_intent(:'ta'::uuid, 'application/pdf', 100, 'iph') \gset

select reference as ref1, was_created as created1, submission_id as sid1
from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789',
                   null, 3, repeat('a', 64)) \gset
select s011_true(:'created1'::boolean, '[B1] the first call creates the submission (was_created true)');

reset role;
select s011_text((select payload_hash from submission where id = :'sid1'::uuid), repeat('a', 64), '[B2] the payload hash is stored on the submission');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

select reference as ref1b, was_created as created1b
from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789',
                   null, 3, repeat('a', 64)) \gset
select s011_text(:'ref1b', :'ref1', '[B3] an identical replay returns the original reference');
select s011_true(not :'created1b'::boolean, '[B3] and says it was not created');

select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":2}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789', null, 3, repeat('b', 64))$q$),
  'err=22023: idempotency_conflict%', '[B4] the same key with a different payload hash raises idempotency_conflict');
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f2', '{"q":1}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789', null, 1, repeat('a', 64))$q$),
  'err=22023: idempotency_conflict%', '[B5] the same key against a DIFFERENT form raises idempotency_conflict even with the same hash');
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789', null, 3, null)$q$),
  'err=22023: idempotency_conflict%', '[B6] a caller that sends NO hash against a stored hash is a conflict: it cannot get the reference by leaving the claim out');
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789', null, 99, repeat('a', 64))$q$),
  'ok', '[B7] a replay with the same hash but a different version argument still returns the original (the version is part of the hash the application computes, so a real bump arrives as a different hash and is a conflict)');
-- A row from before 011 (or one made by a caller that sent no hash) has a null hash: it is accepted, and documented.
select reference as ref_legacy from public_submit(:'ta'::uuid, 'f1', '{"q":5}'::jsonb, '{"legal_name":"Legacy Hash"}'::jsonb, null, 'legacy-null-hash-key-0123456', null, 3, null) \gset
select reference as ref_legacy2 from public_submit(:'ta'::uuid, 'f1', '{"q":5}'::jsonb, '{"legal_name":"Legacy Hash"}'::jsonb, null, 'legacy-null-hash-key-0123456', null, 3, repeat('9', 64)) \gset
select s011_text(:'ref_legacy2', :'ref_legacy', '[B7b] a stored NULL hash (a pre-011 row) is accepted on a replay that presents one: it is the one documented gap');

reset role;
select s011_eq((select count(*) from submission where tenant_id = :'ta'::uuid and idempotency_key = 'idem-key-one-0123456789'), 1,
  '[B8] after all of that there is still exactly one submission for the key');
select s011_eq((select count(*) from audit_event where entity_id = :'sid1'::uuid and action = 'submission.created'), 1,
  '[B8] and exactly one submission.created audit row');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

-- The idempotency key is per tenant: tenant B may use the same text for its own submission.
select set_config('app.tenant_id', :'tb', false);
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.tb')::uuid, 'f1', '{"q":9}'::jsonb, '{"legal_name":"Idem B"}'::jsonb, null, 'idem-key-one-0123456789', null, 1, repeat('c', 64))$q$),
  'ok', '[B9] another tenant can use the same key text for its own submission');
select set_config('app.tenant_id', :'ta', false);

-- ===========================================================================
-- [C] A stale form version is refused
-- ===========================================================================
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Stale V"}'::jsonb, null, 'stale-version-key-0123456', null, 2, repeat('d', 64))$q$),
  'err=22023: form_version_changed%', '[C1] version 2 against a form at version 3 raises form_version_changed');
reset role;
select s011_eq((select count(*) from submission where idempotency_key = 'stale-version-key-0123456'), 0, '[C2] and nothing was created');
select s011_eq((select count(*) from business where legal_name = 'Stale V'), 0, '[C2] not even the business');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Ok V"}'::jsonb, null, 'ok-version-key-0123456789', null, 3, repeat('e', 64))$q$),
  'ok', '[C3] the current version (3) is accepted');
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"No V"}'::jsonb, null, 'no-version-key-0123456789a', null, null, null)$q$),
  'ok', '[C4] a caller that asserts no version (null) is not checked: the argument is optional');
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Bad H"}'::jsonb, null, 'bad-hash-key-0123456789ab', null, 3, 'NOT-A-HASH')$q$),
  'err=22023%', '[C5] a payload hash that is not 64 lowercase hex characters is refused');

-- ===========================================================================
-- [D] Upload metadata is kept
-- ===========================================================================
select storage_key as kd from issue_upload_intent(:'ta'::uuid, 'application/pdf', 2048, 'iph', 'lease.pdf', repeat('f', 64)) \gset
select storage_key as kd2 from issue_upload_intent(:'ta'::uuid, 'image/png', 512, 'iph') \gset
select s011_like(s011_run($q$select * from issue_upload_intent(current_setting('t11.ta')::uuid, 'application/pdf', 100, 'iph', 'x.pdf', 'xyz')$q$),
  'err=%', '[D1] a checksum that is not 64 hex characters is refused');
select s011_like(s011_run($q$select * from issue_upload_intent(current_setting('t11.ta')::uuid, 'application/pdf', 100, 'iph', repeat('n', 256), repeat('a', 64))$q$),
  'err=%', '[D2] a file name over 255 characters is refused');
select s011_like(s011_run($q$select * from issue_upload_intent(current_setting('t11.ta')::uuid, 'application/x-msdownload', 100, 'iph', 'a.exe', repeat('a', 64))$q$),
  'err=22023: content_type_not_allowed%', '[D3] the content type allow-list still holds');

select submission_id as sid_d, reference as ref_d
from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Docs D"}'::jsonb, array[:'kd', :'kd2']::text[], 'docs-key-0123456789abcdef', null, 3, repeat('1', 64)) \gset
reset role;
select s011_text((select filename from submission_document where storage_key = :'kd'), 'lease.pdf', '[D4] public_submit copies the file name into submission_document');
select s011_text((select checksum from submission_document where storage_key = :'kd'), repeat('f', 64), '[D4] and the checksum');
select s011_text((select filename from submission_document where storage_key = :'kd2'), :'kd2', '[D5] with no name given, filename falls back to the storage key');
select s011_text((select checksum from submission_document where storage_key = :'kd2'), '', '[D5] and checksum to the empty string');
select s011_eq((select byte_size from submission_document where storage_key = :'kd'), 2048, '[D6] byte_size is the size the caller passed (the actual size), not a limit');
select s011_text((select scan_status from submission_document where storage_key = :'kd'), 'pending', '[D7] every document starts pending: nothing marks a file clean on insert');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

-- ===========================================================================
-- [E] The stale-intent sweep
-- ===========================================================================
select storage_key as e_old   from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select storage_key as e_new   from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select storage_key as e_cons  from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select set_config('app.tenant_id', :'tb', false);
select storage_key as e_other from issue_upload_intent(:'tb'::uuid, 'application/pdf', 10, 'iph') \gset
select set_config('app.tenant_id', :'ta', false);
select submission_id as sid_e from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Sweep E"}'::jsonb, array[:'e_cons']::text[], 'sweep-key-0123456789abcdef', null, 3, repeat('2', 64)) \gset
:to_priv
update upload_intent set created_at = now() - interval '3 days', expires_at = now() - interval '2 days' where storage_key in (:'e_old', :'e_cons', :'e_other');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

select s011_true(:'e_old' in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '0')),
  '[E1] the sweep lists an unconsumed intent whose expires_at has passed');
select s011_true(:'e_new' not in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '0')),
  '[E2] it does not list one that has not expired yet');
select s011_true(:'e_cons' not in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '0')),
  '[E3] it does not list a consumed one, however old');
select s011_true(:'e_other' not in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '0')),
  '[E4] it does not list another tenant''s intent');
select s011_like(s011_run($q$select * from list_unconsumed_upload_keys(current_setting('t11.tb')::uuid, interval '0')$q$),
  'err=42501: tenant_mismatch%', '[E5] asking for another tenant''s keys is refused outright');

select s011_like(s011_run($q$select * from delete_unconsumed_upload_keys(current_setting('t11.ta')::uuid, array[]::text[], interval '0')$q$),
  'ok', '[E6] deleting an empty list is a no-op, not an error');
select count(*) as e_deleted from delete_unconsumed_upload_keys(:'ta'::uuid, array[:'e_old', :'e_new', :'e_cons', :'e_other']::text[], interval '0') \gset
select s011_eq(:'e_deleted'::bigint, 1, '[E7] of four named keys only the unconsumed, old, own-tenant one is deleted (and reported)');
:to_priv
select s011_eq((select count(*) from upload_intent where storage_key = :'e_old'), 0, '[E8] the old intent row is gone');
select s011_eq((select count(*) from upload_intent where storage_key in (:'e_new', :'e_cons', :'e_other')), 3, '[E8] the recent, the consumed and the other tenant''s are all still there');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

select s011_like(s011_run($q$delete from upload_intent$q$), 'err=42501%', '[E9] portico_app still cannot delete upload_intent directly');
:to_scanner
select set_config('app.tenant_id', '', false);
select s011_eq((select count(*) from list_tenant_ids() where tenant_id in (:'ta'::uuid, :'tb'::uuid)), 2, '[E10] with no tenant in the session list_tenant_ids lists the tenants, for the hourly sweep to walk');
select set_config('app.tenant_id', :'ta', false);
select s011_eq((select count(*) from list_tenant_ids()), 1, '[E10] with a tenant in the session it lists only that tenant');

-- ===========================================================================
-- [F] The audited scan verdict
-- ===========================================================================
:to_priv
select id::text as d1 from submission_document where storage_key = :'kd' \gset
select id::text as d2 from submission_document where storage_key = :'kd2' \gset
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'pending', '[F0] the fixture document is pending');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);

select s011_like(s011_run($q$update submission_document set scan_status = 'clean'$q$), 'err=42501%', '[F1] portico_app still cannot set scan_status directly');
:to_scanner

select outcome as f_out, status as f_status from set_document_scan_status(:'d1'::uuid, 'clean', 'clamd: OK') \gset
select s011_text(:'f_out', 'applied', '[F2] pending -> clean is applied');
select s011_text(:'f_status', 'clean', '[F2] and reports the new status');
:to_priv
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'clean', '[F3] the row really is clean');
select s011_eq((select count(*) from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_set'), 1, '[F4] one audit row for the applied verdict');
select s011_text((select after->>'detail' from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_set'), 'clamd: OK', '[F4] carrying the detail');
select s011_text((select actor_type from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_set'), 'system', '[F4] as a system actor');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

select outcome as f_out from set_document_scan_status(:'d1'::uuid, 'clean') \gset
select s011_text(:'f_out', 'rejected_terminal', '[F5] clean -> clean is refused');
select outcome as f_out from set_document_scan_status(:'d1'::uuid, 'infected') \gset
select s011_text(:'f_out', 'rejected_terminal', '[F6] clean -> infected is refused: nothing leaves a terminal state');
select outcome as f_out from set_document_scan_status(:'d1'::uuid, 'pending') \gset
select s011_text(:'f_out', 'rejected_invalid_status', '[F7] a move back to pending is not a verdict');
select outcome as f_out from set_document_scan_status(:'d2'::uuid, 'quarantined') \gset
select s011_text(:'f_out', 'rejected_invalid_status', '[F8] an unknown status is refused');
select outcome as f_out from set_document_scan_status(gen_random_uuid(), 'clean') \gset
select s011_text(:'f_out', 'not_found', '[F9] a document that does not exist is refused');
:to_priv
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'clean', '[F10] after every refusal the status is unchanged');
select s011_text((select scan_status from submission_document where id = :'d2'::uuid), 'pending', '[F10] and the untouched document is still pending');
select s011_eq((select count(*) from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_rejected'), 3, '[F11] every REJECTED call left an audit row (three on d1)');
select s011_text((select after->>'outcome' from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_rejected' order by id limit 1), 'rejected_terminal', '[F11] saying why');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

-- Terminal states of the other two verdicts, and the other tenant's documents.
select outcome as f_out from set_document_scan_status(:'d2'::uuid, 'infected', 'clamd: Eicar-Test FOUND') \gset
select s011_text(:'f_out', 'applied', '[F12] pending -> infected is applied');
select outcome as f_out from set_document_scan_status(:'d2'::uuid, 'clean') \gset
select s011_text(:'f_out', 'rejected_terminal', '[F13] infected -> clean is refused: an infected file can never be released');

select set_config('app.tenant_id', :'tb', false);
select outcome as f_out from set_document_scan_status(:'d1'::uuid, 'skipped') \gset
select s011_text(:'f_out', 'not_found', '[F14] tenant B''s session cannot reach tenant A''s document (it is not even visible)');
select set_config('app.tenant_id', :'ta', false);

:to_priv
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'clean', '[F15] tenant A''s document was not touched by tenant B');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);
select storage_key as kd3 from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select submission_id as sid_f from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Verdict F"}'::jsonb, array[:'kd3']::text[], 'verdict-key-0123456789abcd', null, 3, repeat('3', 64)) \gset
:to_priv
select id::text as d3 from submission_document where storage_key = :'kd3' \gset
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);
select outcome as f_out from set_document_scan_status(:'d3'::uuid, 'clean') \gset
select s011_text(:'f_out', 'rejected_actor', '[F16] a business actor cannot release a file, even its own');
select set_config('app.actor_type', 'staff', false);
select outcome as f_out from set_document_scan_status(:'d3'::uuid, 'skipped', 'scanner disabled') \gset
select s011_text(:'f_out', 'applied', '[F16b] a staff actor on the scanner connection can record a verdict (skipped): the actor check is only a tripwire');
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'ok', '[F18] the scanner connection has no actor (an anonymous session) and can record a verdict: that is how the worker runs');
-- The request path (portico_app) may not, whatever actor it is talked into: anonymous, staff or business, each 42501 scanner_only.
:to_app
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501%', '[F17] an ANONYMOUS request session on portico_app cannot record a verdict (no EXECUTE: the first wall)');
select set_config('app.actor_type', 'staff', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501%', '[F17] a STAFF request session on portico_app cannot record a verdict, whatever set_config says');
select set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501%', '[F17] a BUSINESS request session on portico_app cannot record a verdict');
select s011_like(s011_run($q$select * from list_pending_documents(current_setting('app.tenant_id')::uuid)$q$), 'err=42501%', '[F17] nor read the scan queue');
-- The SECOND wall, tested on its own: a login that is NOT portico_scanner but DOES hold EXECUTE (a throwaway probe role, granted it here) is still
-- refused inside the function. (A superuser would pass pg_has_role, so a superuser is not the probe.)
:to_priv
-- The probe role is CLUSTER-wide, so its name carries this database's name: the mutation gate runs this suite on several clones of one cluster at once, and a
-- shared name made one clone's `drop role` fail on the privileges another clone had just granted it (W5.2 merge: control failed on 3 of 8 copies).
select 's011_probe_' || substr(md5(current_database()), 1, 10) as probe \gset
select format('create role %I nologin', :'probe') where not exists (select 1 from pg_roles where rolname = :'probe') \gexec
grant usage on schema public to :"probe";
grant execute on function set_document_scan_status(uuid, text, text), list_pending_documents(uuid, timestamptz, uuid) to :"probe";
set session authorization :"probe";
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'staff', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501: scanner_only%', '[F17] a session that logged in as anything but portico_scanner is refused INSIDE the function too (session_user, which set_config cannot change), even holding EXECUTE and with a staff actor');
select s011_like(s011_run($q$select * from list_pending_documents(current_setting('app.tenant_id')::uuid)$q$), 'err=42501: scanner_only%', '[F17] and so is the scan queue');
:to_priv
revoke execute on function set_document_scan_status(uuid, text, text), list_pending_documents(uuid, timestamptz, uuid) from :"probe";
revoke usage on schema public from :"probe";
drop role :"probe";
:to_scanner
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select set_config('app.tenant_id', '', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501%', '[F19] with no tenant in the session the call is refused');

:to_priv

-- ===========================================================================
-- [G] The walls the 008 matrix stands on are still where they were
-- ===========================================================================
reset role;
select s011_true(not has_table_privilege('portico_definer', 'submission_document', 'DELETE'), '[G1] the definer cannot delete documents');
select s011_true(not has_table_privilege('portico_definer', 'submission_document', 'UPDATE')
                 and has_column_privilege('portico_definer', 'submission_document', 'scan_status', 'UPDATE')
                 and not has_column_privilege('portico_definer', 'submission_document', 'filename', 'UPDATE'),
  '[G2] the definer can update submission_document.scan_status and no other column');
select s011_true(has_table_privilege('portico_definer', 'upload_intent', 'DELETE')
                 and not has_table_privilege('portico_definer', 'submission', 'DELETE'),
  '[G3] the definer may delete upload_intent (the sweep) and still nothing else');
select s011_true(not has_table_privilege('portico_app', 'upload_intent', 'DELETE')
                 and not has_column_privilege('portico_app', 'submission_document', 'scan_status', 'UPDATE'),
  '[G4] portico_app itself gained nothing');

-- ===========================================================================
-- [H] The definer's OWN walls for the three policies 011 adds. Acting as portico_definer with tenant A in the
-- session (only a superuser can: it is NOLOGIN), it reads, updates and deletes nothing that belongs to tenant B.
-- Every function above also checks the tenant itself, so only a test AS the role can tell the policy is real.
-- Each denial has a control that succeeds for tenant A, so a denial is the policy and not an empty table.
-- ===========================================================================
set role portico_app;
select set_config('app.tenant_id', :'tb', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select storage_key as hb_k from issue_upload_intent(:'tb'::uuid, 'application/pdf', 10, 'iph') \gset
select submission_id as sid_hb from public_submit(:'tb'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"B Doc"}'::jsonb, array[:'hb_k']::text[], 'hb-key-0123456789abcdefgh', null, 1, repeat('4', 64)) \gset
select set_config('app.tenant_id', :'ta', false);
select storage_key as ha_k from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select submission_id as sid_ha from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"A Doc"}'::jsonb, array[:'ha_k']::text[], 'ha-key-0123456789abcdefgh', null, 3, repeat('5', 64)) \gset
reset role;
-- a recent, unconsumed intent in each tenant for the delete probe
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at)
values (:'ta'::uuid, 'h-intent-a-' || :'slug', 'application/pdf', 10, now() + interval '1 day'),
       (:'tb'::uuid, 'h-intent-b-' || :'slug', 'application/pdf', 10, now() + interval '1 day');

-- Two tenants of their own, whose documents are ALL pending: an unfiltered UPDATE with a CONSTANT (no column is read, so the
-- table's SELECT policy is not consulted and the UPDATE policy's own tenant wall is all that stands between the statement and
-- every tenant's rows) is then legal for every row, and the terminal-state trigger has nothing to object to.
reset role;
insert into tenant (slug, name) values (:'slug' || '-hc', 'Tenant HC'), (:'slug' || '-hd', 'Tenant HD');
select (select id::text from tenant where slug = :'slug' || '-hc') as thc, (select id::text from tenant where slug = :'slug' || '-hd') as thd \gset
insert into form_definition (tenant_id, key, version, title, is_active, schema) values
  (:'thc', 'f1', 1, 'HC', true, '{"sections":[]}'), (:'thd', 'f1', 1, 'HD', true, '{"sections":[]}');
set role portico_app;
select set_config('app.tenant_id', :'thc', false), set_config('app.actor_type', '', false);
select storage_key as hc_k from issue_upload_intent(:'thc'::uuid, 'application/pdf', 10, 'iph') \gset
select submission_id as sid_hc from public_submit(:'thc'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"HC Doc"}'::jsonb, array[:'hc_k']::text[], 'hc-key-0123456789abcdefgh', null, 1, repeat('7', 64)) \gset
select set_config('app.tenant_id', :'thd', false);
select storage_key as hd_k from issue_upload_intent(:'thd'::uuid, 'application/pdf', 10, 'iph') \gset
select submission_id as sid_hd from public_submit(:'thd'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"HD Doc"}'::jsonb, array[:'hd_k']::text[], 'hd-key-0123456789abcdefgh', null, 1, repeat('8', 64)) \gset
reset role;

select set_config('app.tenant_id', :'thc', false), set_config('app.actor_type', '', false);
set role portico_definer;
select s011_true((select count(*) from submission_document where tenant_id = :'thc'::uuid) > 0
                 and (select count(*) from submission_document where tenant_id = :'thd'::uuid) = 0,
  '[H1] as the definer with tenant HC in the session, submission_document shows HC''s rows and not one of HD''s');
select s011_eq((select count(*) from submission_document), (select count(*) from submission_document where tenant_id = :'thc'::uuid),
  '[H1] and an unfiltered read of it returns only HC''s rows');

select s011_like(s011_run($q$update submission_document set scan_status = 'skipped'$q$), 'ok',
  '[H2] the unfiltered UPDATE runs: every row it can reach is pending (a wider wall would reach other tenants'' settled rows and be stopped by the terminal-state trigger, which this reports as a failure)');
reset role;
select s011_true((select count(*) > 0 and bool_and(scan_status = 'skipped') from submission_document where tenant_id = :'thc'::uuid),
  '[H2] an unfiltered UPDATE of submission_document by the definer changed tenant HC''s documents');
select s011_true((select count(*) > 0 and bool_and(scan_status = 'pending') from submission_document where tenant_id = :'thd'::uuid),
  '[H2] and left tenant HD''s documents pending');

-- upload_intent: tenant A and B again (the sweep probe).
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
set role portico_definer;
delete from upload_intent;
reset role;
select s011_eq((select count(*) from upload_intent where tenant_id = :'ta'::uuid), 0,
  '[H3] an unfiltered DELETE of upload_intent by the definer removed tenant A''s intents');
select s011_true((select count(*) from upload_intent where tenant_id = :'tb'::uuid) > 0,
  '[H3] and left every one of tenant B''s');

-- ===========================================================================
-- [I] A refused request removes only the intents ITS OWN transaction issued (delete_own_unconsumed_upload_keys, review item 2)
-- ===========================================================================
reset role;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
set role portico_app;
select storage_key as i_own from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select submission_id as sid_i from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Replay I"}'::jsonb, array[:'i_own']::text[], 'replay-i-key-0123456789abc', null, 3, repeat('6', 64)) \gset
select storage_key as i_older from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
-- One request = one transaction: a refused request issues its intents and removes them again before it ends.
begin;
select storage_key as i_replay from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select count(*) as i_deleted from delete_own_unconsumed_upload_keys(:'ta'::uuid, array[:'i_own', :'i_replay', :'i_older']::text[]) \gset
commit;
select s011_eq(:'i_deleted'::bigint, 1, '[I1] named with the original''s CONSUMED key and an intent from an EARLIER request, a replay''s cleanup deletes only what its OWN transaction issued, and reports only that');
:to_priv
select s011_eq((select count(*) from upload_intent where storage_key = :'i_older' and consumed_at is null), 1, '[I1] the earlier request''s unconsumed intent is untouched');
select s011_eq((select count(*) from upload_intent where storage_key = :'i_own' and consumed_at is not null), 1, '[I2] the original''s consumed intent is intact');
select s011_eq((select count(*) from submission_document where storage_key = :'i_own'), 1, '[I2] and so is its document row');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

-- Fixture documents for [J] and [K]: one in each state, made as the privileged role (which the trigger allows).
reset role;
insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status) values
  (:'ta'::uuid, :'sid_d'::uuid, 'inf.pdf',  'application/pdf', 1, 'j-inf-'  || :'slug', repeat('b', 64), 'infected'),
  (:'ta'::uuid, :'sid_d'::uuid, 'cln.pdf',  'application/pdf', 1, 'j-cln-'  || :'slug', repeat('b', 64), 'clean'),
  (:'ta'::uuid, :'sid_d'::uuid, 'pnd.pdf',  'application/pdf', 1, 'j-pnd-'  || :'slug', repeat('b', 64), 'pending'),
  (:'ta'::uuid, :'sid_d'::uuid, 'fld.pdf',  'application/pdf', 1, 'j-fld-'  || :'slug', repeat('b', 64), 'pending');
select set_config('t11.d_infected', (select id::text from submission_document where storage_key = 'j-inf-' || :'slug'), false),
       set_config('t11.d_clean',    (select id::text from submission_document where storage_key = 'j-cln-' || :'slug'), false),
       set_config('t11.d_pending',  (select id::text from submission_document where storage_key = 'j-pnd-' || :'slug'), false);
select id::text as d_failed from submission_document where storage_key = 'j-fld-' || :'slug' \gset

-- ===========================================================================
-- [J] A document is born pending and its scan_status only ever moves pending -> verdict (review items 3, 4)
-- ===========================================================================
reset role;
select set_config('app.actor_type', 'staff', false);
set role portico_app;
select s011_like(s011_run(format($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
                                    values (%L, %L, 'born.pdf', 'application/pdf', 1, %L, '', 'clean')$q$, :'ta', :'sid_ha', 'born-clean-' || :'slug')),
  'err=42501: scan_status_must_start_pending%', '[J1] a STAFF session cannot insert a document that is already clean');
select s011_like(s011_run(format($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                                    values (%L, %L, 'born2.pdf', 'application/pdf', 1, %L, '')$q$, :'ta', :'sid_ha', 'born-pending-' || :'slug')),
  'ok', '[J2] the same insert as pending is allowed (control)');
reset role;
select set_config('app.actor_type', '', false);
select s011_eq((select count(*) from submission_document where storage_key = 'born-clean-' || :'slug'), 0, '[J3] and nothing was born clean');

select s011_like(s011_run($q$update submission_document set scan_status = 'clean' where id = current_setting('t11.d_infected')::uuid$q$),
  'err=P0001: scan_status_transition_refused%', '[J4] even the migration role cannot move infected -> clean: the schema enforces the terminal state');
select s011_like(s011_run($q$update submission_document set scan_status = 'pending' where id = current_setting('t11.d_clean')::uuid$q$),
  'err=P0001: scan_status_transition_refused%', '[J5] nor clean -> pending');
select s011_like(s011_run($q$update submission_document set scan_status = 'clean' where id = current_setting('t11.d_clean')::uuid$q$),
  'ok', '[J6] clean -> clean is not a change: allowed, and changes nothing (the function refuses it before this)');
select s011_like(s011_run($q$update submission_document set scan_status = 'clean' where id = current_setting('t11.d_pending')::uuid$q$),
  'ok', '[J7] pending -> clean is the one legal move');

-- ===========================================================================
-- [K] The verdict function: status length, scan_failed, and intents locked in key order (review items 8, 9)
-- ===========================================================================
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
:to_scanner
select outcome as k_out from set_document_scan_status(:'d1'::uuid, repeat('x', 500)) \gset
select s011_text(:'k_out', 'rejected_invalid_status', '[K1] a 500 character status is refused like any unknown one');
:to_priv
select s011_true((select max(length(after->>'requested')) from audit_event where entity_id = :'d1'::uuid and after->>'requested' like 'xxxx%') <= 32,
  '[K1] and the audit row stores at most 32 characters of it');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
select outcome as k_out, status as k_status from set_document_scan_status(:'d_failed'::uuid, 'scan_failed', 'unreachable: connection refused') \gset
select s011_text(:'k_out', 'scan_failed', '[K2] scan_failed is its own outcome (unreachable, timeout, size exceeded), not a misuse of pending');
select s011_text(:'k_status', 'pending', '[K2] and the document stays pending');
:to_priv
select s011_eq((select count(*) from audit_event where entity_id = :'d_failed'::uuid and action = 'document.scan_failed'), 1, '[K3] with an audit row of its own kind');
select s011_text((select after->>'detail' from audit_event where entity_id = :'d_failed'::uuid and action = 'document.scan_failed'), 'unreachable: connection refused', '[K3] carrying the reason');
select s011_text((select scan_status from submission_document where id = :'d_failed'::uuid), 'pending', '[K3] the row is still pending');
:to_scanner
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
select outcome as k_out from set_document_scan_status(:'d1'::uuid, 'scan_failed', 'late failure') \gset
select s011_text(:'k_out', 'rejected_terminal', '[K4] a scan_failed report about a document that already has a verdict is refused: nothing leaves a terminal state');
:to_priv

-- ===========================================================================
-- [L] Constraints (review item 10)
-- ===========================================================================
select s011_true((select bool_and(convalidated) from pg_constraint where conname in ('submission_payload_hash_check', 'upload_intent_checksum_check', 'upload_intent_filename_check', 'submission_document_checksum_check')),
  '[L1] the four checks are validated, not left NOT VALID');
select s011_like(s011_run(format($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                                    values (%L, %L, 'sum.pdf', 'application/pdf', 1, %L, 'forged')$q$, :'ta', :'sid_ha', 'bad-sum-' || :'slug')),
  'err=23514%', '[L2] a document checksum must be empty or 64 lowercase hex characters');
select s011_like(s011_run(format($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                                    values (%L, %L, 'sum.pdf', 'application/pdf', 1, %L, %L)$q$, :'ta', :'sid_ha', 'ok-sum-' || :'slug', repeat('a', 64))),
  'ok', '[L2] and a real SHA-256 is accepted (control)');

-- ===========================================================================
-- [M] The intent quota (W2.2 round 2, security 3) and known_storage_keys (round 2, security 5)
-- Fresh tenants of their own, so no other section's intents are counted.
-- ===========================================================================
reset role;
insert into tenant (slug, name) values (:'slug' || '-q1', 'Quota 1'), (:'slug' || '-q2', 'Quota 2'), (:'slug' || '-q3', 'Quota 3');
select (select id::text from tenant where slug = :'slug' || '-q1') as tq1,
       (select id::text from tenant where slug = :'slug' || '-q2') as tq2,
       (select id::text from tenant where slug = :'slug' || '-q3') as tq3 \gset

-- 50 outstanding intents of one source in q1, 5 of them old enough not to count (created more than an hour ago).
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at)
select :'tq1'::uuid, 'mq1-' || g || '-' || :'slug', 'application/pdf', 10, 'qip', now() + interval '24 hours' from generate_series(1, 50) g;
select set_config('app.tenant_id', :'tq1', false), set_config('app.actor_type', '', false);
set role portico_app;
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq1', 'qip')), 'err=54000: upload_quota_exceeded%',
  '[M1] the 51st outstanding intent of one source in the last hour is refused with 54000 upload_quota_exceeded');
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq1', 'qip-other')), 'ok',
  '[M2] another source in the same tenant is not affected');
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, null)', :'tq1')), 'ok',
  '[M3] a caller that does not know the source (null ip_hash) is held to the tenant cap only');
reset role;
update upload_intent set consumed_at = now() where storage_key = 'mq1-1-' || :'slug';
set role portico_app;
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq1', 'qip')), 'err=54000:%',
  '[M4] a CONSUMED intent still counts (round 4: a consumed intent is a committed upload, and committed uploads are what the caps are about)');
reset role;
update upload_intent set created_at = now() - interval '2 hours', expires_at = now() + interval '22 hours' where storage_key in ('mq1-2-' || :'slug', 'mq1-3-' || :'slug');
set role portico_app;
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq1', 'qip')), 'ok',
  '[M4] an intent created more than an hour ago no longer counts toward the count: one slot is free');
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq1', 'qip')), 'ok',
  '[M4] the second old one frees a second slot');
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq1', 'qip')), 'err=54000:%',
  '[M4] and a third is refused: two freed slots, not three');

-- bytes per source: 19 x 10 MiB, then one more 10 MiB reaches 200 MiB exactly (allowed), then one byte over is refused.
reset role;
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at)
select :'tq2'::uuid, 'mq2-' || g || '-' || :'slug', 'application/pdf', 10485760, 'bip', now() + interval '24 hours' from generate_series(1, 19) g;
select set_config('app.tenant_id', :'tq2', false), set_config('app.actor_type', '', false);
set role portico_app;
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10485760, %L)', :'tq2', 'bip')), 'ok',
  '[M5] reaching exactly 200 MiB outstanding for one source is allowed');
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 1, %L)', :'tq2', 'bip')), 'err=54000:%',
  '[M5] one byte over 200 MiB is refused');

-- the tenant cap, whoever the sources are: 2000 intents, and 5 GiB.
reset role;
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at)
select :'tq3'::uuid, 'mq3-' || g || '-' || :'slug', 'application/pdf', 10, 'src-' || g, now() + interval '24 hours' from generate_series(1, 2000) g;
select set_config('app.tenant_id', :'tq3', false), set_config('app.actor_type', '', false);
set role portico_app;
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq3', 'a-new-source')), 'err=54000:%',
  '[M6] the 2001st outstanding intent in a tenant is refused, from a source that has none');
reset role;
select s011_eq((select count(*) from upload_intent where tenant_id = :'tq3'::uuid), 2000, '[M6] and a refused call left nothing behind');
update upload_intent set created_at = now() - interval '2 hours', expires_at = now() + interval '22 hours' where tenant_id = :'tq3'::uuid and storage_key like 'mq3-1%';
set role portico_app;
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq3', 'a-new-source')), 'ok',
  '[M7] intents created more than an hour ago free the tenant cap');

-- the tenant byte cap, 5 GiB: 511 x 10 MiB, one more reaches it exactly (allowed), one byte over is refused.
reset role;
insert into tenant (slug, name) values (:'slug' || '-q4', 'Quota 4');
select (select id::text from tenant where slug = :'slug' || '-q4') as tq4 \gset
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at)
select :'tq4'::uuid, 'mq4-' || g || '-' || :'slug', 'application/pdf', 10485760, 'src-' || g, now() + interval '24 hours' from generate_series(1, 511) g;
select set_config('app.tenant_id', :'tq4', false), set_config('app.actor_type', '', false);
set role portico_app;
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10485760, %L)', :'tq4', 'x')), 'ok',
  '[M7] reaching exactly 5 GiB outstanding in a tenant is allowed');
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 1, %L)', :'tq4', 'y')), 'err=54000:%',
  '[M7] one byte over 5 GiB is refused');

-- known_storage_keys: a key the tenant has as an intent or as a document, and nothing else.
:to_priv
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
:to_app
select storage_key as m_intent from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'm8iph') \gset
:to_scanner
select s011_eq((select count(*) from known_storage_keys(:'ta'::uuid, array[:'i_own', 'no/such-key']::text[])), 1,
  '[M8] known_storage_keys names a key that is a consumed intent and a document, and not one that is neither');
select s011_eq((select count(*) from known_storage_keys(:'ta'::uuid, array[]::text[])), 0, '[M8] and an empty list asks nothing');
select s011_eq((select count(*) from known_storage_keys(:'ta'::uuid, array['j-pnd-' || :'slug']::text[])), 1,
  '[M8] a key that is ONLY a document (no intent row) is known');
select s011_eq((select count(*) from known_storage_keys(:'ta'::uuid, array[:'m_intent']::text[])), 1,
  '[M8] a key that is ONLY an unconsumed intent (no document) is known');
select set_config('app.tenant_id', :'tb', false);
select s011_eq((select count(*) from known_storage_keys(:'tb'::uuid, array[:'i_own']::text[])), 0,
  '[M9] another tenant asking about the first tenant''s key learns nothing');
select s011_like(s011_run(format('select 1 from known_storage_keys(%L::uuid, array[''x''])', :'ta')), 'err=%',
  '[M9] and asking as tenant A while the session is tenant B is refused');
-- The function's own tenant filter, proved ALONE: make every SELECT-capable definer policy on the two tables permissive (so the policy wall is gone) inside a
-- transaction that is rolled back, and ask again. Without the function's `tenant_id = p_tenant` this would show tenant A's key to tenant B's session.
begin;
:to_priv
do $p$
declare r record;
begin
  for r in select tablename, policyname from pg_policies
           where schemaname = 'public' and tablename in ('upload_intent', 'submission_document') and 'portico_definer' = any (roles) and cmd in ('SELECT', 'ALL') loop
    execute format('alter policy %I on %I using (true)', r.policyname, r.tablename);
  end loop;
end $p$;
select s011_eq((select count(*) from pg_policies where tablename in ('upload_intent', 'submission_document') and 'portico_definer' = any (roles) and cmd in ('SELECT', 'ALL') and qual = 'true'),
               (select count(*) from pg_policies where tablename in ('upload_intent', 'submission_document') and 'portico_definer' = any (roles) and cmd in ('SELECT', 'ALL')),
  '[M9b] (control) every SELECT policy of the definer on these tables is now permissive inside this transaction');
:to_priv
select set_config('app.tenant_id', :'tb', false), set_config('app.actor_type', '', false);
:to_scanner
select s011_eq((select count(*) from known_storage_keys(:'tb'::uuid, array[:'i_own']::text[])), 0,
  '[M9b] with the policy wall gone, tenant B still learns nothing about tenant A''s key: the function''s own tenant filter holds on its own');
select s011_eq((select count(*) from known_storage_keys(:'tb'::uuid, array['j-cln-' || :'slug']::text[])), 0,
  '[M9b] and the DOCUMENT side too: with the policy wall gone, tenant B still learns nothing about tenant A''s document key (round 4, QA 8)');
:to_priv
select s011_eq((select count(*) from submission_document where storage_key = 'j-cln-' || :'slug'), 1, '[M9b] (control) that document key exists, so the 0 above is the function''s filter and not an empty table');
:to_scanner
rollback;
select s011_eq((select count(*) from pg_policies where tablename in ('upload_intent', 'submission_document') and 'portico_definer' = any (roles) and qual = 'true' and cmd in ('SELECT', 'ALL')), 0,
  '[M9b] and the rollback put the policies back');
:to_priv
select s011_true((select has_function_privilege('portico_scanner', 'known_storage_keys(uuid, text[])', 'execute')
                  and not has_function_privilege('portico_app', 'known_storage_keys(uuid, text[])', 'execute')
                  and not has_function_privilege('public', 'known_storage_keys(uuid, text[])', 'execute')),
  '[M10] known_storage_keys is executable by portico_scanner only');

-- ===========================================================================
-- [N] Round 3: bytes are counted over the whole 24 hour life; a submission carries at most 20 files; the old expiry index is gone
-- ===========================================================================
reset role;
insert into tenant (slug, name) values (:'slug' || '-q5', 'Quota 5');
select (select id::text from tenant where slug = :'slug' || '-q5') as tq5 \gset
-- 19 x 10 MiB for one source, all created HOURS ago (outside the one-hour COUNT window) but still unswept: they still hold 190 MiB of disk.
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, created_at, expires_at)
select :'tq5'::uuid, 'mq5-' || g || '-' || :'slug', 'application/pdf', 10485760, 'old-ip', now() - interval '12 hours', now() + interval '12 hours' from generate_series(1, 19) g;
select set_config('app.tenant_id', :'tq5', false), set_config('app.actor_type', '', false);
set role portico_app;
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10485760, %L)', :'tq5', 'old-ip')), 'ok',
  '[N1] 190 MiB held by intents hours old plus one more 10 MiB reaches exactly 200 MiB: allowed');
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 1, %L)', :'tq5', 'old-ip')), 'err=54000%',
  '[N1] and one byte more is refused: the byte cap counts the intents'' whole 24 hour life, not only the last hour');
select s011_like(s011_run(format('select 1 from public_submit(%L::uuid, ''f1'', ''{"q":1}''::jsonb, ''{"legal_name":"Too Many"}''::jsonb, array(select ''k'' || g from generate_series(1, 21) g), ''toomany-key-0123456789abcde'', null, 3, null)', :'tq5')),
  'err=22023: too_many_files%', '[N2] a submission naming 21 files is refused before anything is read or locked');
reset role;
select s011_true(to_regclass('upload_intent_expiry_idx') is null, '[N3] the unused 003 expiry index is gone (upload_intent_sweep_idx serves the one query that reads by expiry)');
select s011_true(to_regclass('upload_intent_sweep_idx') is not null, '[N3] and the sweep index is there');
select s011_true((select bool_and(convalidated) from pg_constraint where conname in ('submission_payload_hash_check', 'upload_intent_checksum_check', 'upload_intent_filename_check', 'submission_document_checksum_check')),
  '[N4] all four CHECKs were validated (the NOT VALID and VALIDATE steps ran in separate transactions)');

-- ===========================================================================
-- [Q] Round 4 (security 2 and 3): the quota counts COMMITTED uploads (every intent is consumed in the transaction that issued it, so counting only
-- unconsumed ones counted nothing a real visitor ever produces); and the lock cannot be waited on for ever.
-- ===========================================================================
:to_priv
insert into tenant (slug, name) values (:'slug' || '-q6', 'Quota 6');
select (select id::text from tenant where slug = :'slug' || '-q6') as tq6 \gset
-- 50 CONSUMED intents of one source, committed just now (what 50 real submissions leave behind).
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at, consumed_at)
select :'tq6'::uuid, 'mq6-' || g || '-' || :'slug', 'application/pdf', 1000, 'real-ip', now() + interval '24 hours', now() from generate_series(1, 50) g;
-- 19 x 10 MiB CONSUMED two hours ago, from another source: outside the count window, inside the 24 hour byte window.
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, created_at, expires_at, consumed_at)
select :'tq6'::uuid, 'mq6b-' || g || '-' || :'slug', 'application/pdf', 10485760, 'big-ip', now() - interval '2 hours', now() + interval '22 hours', now() - interval '2 hours' from generate_series(1, 19) g;
-- and 5 x 10 MiB CONSUMED thirty hours ago from a third source: outside both windows.
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, created_at, expires_at, consumed_at)
select :'tq6'::uuid, 'mq6c-' || g || '-' || :'slug', 'application/pdf', 10485760, 'ancient-ip', now() - interval '30 hours', now() - interval '6 hours', now() - interval '30 hours' from generate_series(1, 5) g;
select set_config('app.tenant_id', :'tq6', false), set_config('app.actor_type', '', false);
:to_app
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'tq6', 'real-ip')), 'err=54000: upload_quota_exceeded%',
  '[Q1] the 51st upload of one source within the hour is refused when the 50 before it were all CONSUMED (committed submissions)');
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10485760, %L)', :'tq6', 'big-ip')), 'ok',
  '[Q2] 190 MiB of consumed uploads two hours ago plus one more 10 MiB is exactly 200 MiB: allowed (they are outside the count window)');
select s011_like(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 1, %L)', :'tq6', 'big-ip')), 'err=54000:%',
  '[Q2] and one byte more is refused: committed bytes count over the whole 24 hours');
select s011_text(s011_run(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10485760, %L)', :'tq6', 'ancient-ip')), 'ok',
  '[Q3] uploads older than 24 hours count for nothing: 50 MiB of them leave a fresh 10 MiB allowed');
:to_priv
select s011_true((select 'lock_timeout=3s' = any (proconfig) from pg_proc where oid = 'issue_upload_intent(uuid, text, bigint, text, text, text)'::regprocedure),
  '[Q4] issue_upload_intent waits for its tenant lock at most 3 seconds (55P03, which the application answers as "try again later"), never for ever');
select s011_true(to_regclass('upload_intent_quota_idx') is not null, '[Q5] the quota counts are served by an index on (tenant_id, created_at)');

-- ===========================================================================
-- [R] Round 4 (database 4, security 8): the scan queue is paged by a keyset, so a page of stuck documents cannot hide the newer ones behind it;
-- and a partial index serves the one query that reads it.
-- ===========================================================================
:to_priv
insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
select :'ta'::uuid, :'sid_d'::uuid, 'q.pdf', 'application/pdf', 1, 'r-q-' || g || '-' || :'slug', repeat('c', 64), 'pending' from generate_series(1, 250) g;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
:to_scanner
select s011_eq((select count(*) from list_pending_documents(:'ta'::uuid)), 200, '[R1] the first page of the queue is 200 documents, however many wait');
select (select uploaded_at from (select * from list_pending_documents(:'ta'::uuid)) q order by uploaded_at desc, id desc limit 1) as r_at,
       (select id from (select * from list_pending_documents(:'ta'::uuid)) q order by uploaded_at desc, id desc limit 1) as r_id \gset
select s011_true((select count(*) from list_pending_documents(:'ta'::uuid, :'r_at'::timestamptz, :'r_id'::uuid)) >= 50,
  '[R2] a page after the last one of the first lists the documents beyond it (the 250 are all reachable, none is hidden)');
select s011_eq((select count(*) from list_pending_documents(:'ta'::uuid, :'r_at'::timestamptz, :'r_id'::uuid) where (uploaded_at, id) <= (:'r_at'::timestamptz, :'r_id'::uuid)), 0,
  '[R2] and a page never repeats what it was told it had seen');
select s011_true((select bool_and(uploaded_at is not null) from list_pending_documents(:'ta'::uuid)), '[R3] each row carries its uploaded_at, the cursor for the next page');
:to_priv
select s011_true((select indpred is not null from pg_index where indexrelid = to_regclass('submission_document_pending_idx')),
  '[R4] submission_document_pending_idx exists and is PARTIAL (only the pending documents)');
select s011_text((select string_agg(a.attname, ',' order by k.n) from pg_index i cross join lateral unnest(i.indkey) with ordinality k(attnum, n) join pg_attribute a on a.attrelid = i.indrelid and a.attnum = k.attnum
                  where i.indexrelid = to_regclass('submission_document_pending_idx')), 'tenant_id,uploaded_at,id', '[R4] on (tenant_id, uploaded_at, id), the order the queue reads');

-- ===========================================================================
-- [S] Round 5 (security 1, 2, 4; database 7): quota refusals say WHICH cap, are audited once per window, the aggregate is one query on a covering index,
-- and the scanner finds the tenants that have work without walking all of them.
-- ===========================================================================
create function s011_hint(q text) returns text language plpgsql as $f$
declare v_hint text; v_state text;
begin
  execute q;
  return 'ok';
exception when others then
  get stacked diagnostics v_hint = pg_exception_hint, v_state = returned_sqlstate;
  return v_state || ':' || coalesce(v_hint, '');
end $f$;
:to_priv
insert into tenant (slug, name) values (:'slug' || '-s1', 'Hint 1'), (:'slug' || '-s2', 'Hint 2'), (:'slug' || '-s3', 'Hint 3'), (:'slug' || '-s4', 'Hint 4');
select (select id::text from tenant where slug = :'slug' || '-s1') as ts1, (select id::text from tenant where slug = :'slug' || '-s2') as ts2,
       (select id::text from tenant where slug = :'slug' || '-s3') as ts3, (select id::text from tenant where slug = :'slug' || '-s4') as ts4 \gset
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at) select :'ts1'::uuid, 'ms1-' || g || '-' || :'slug', 'application/pdf', 10, 'h-src', now() + interval '24 hours' from generate_series(1, 50) g;
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, created_at, expires_at) select :'ts2'::uuid, 'ms2-' || g || '-' || :'slug', 'application/pdf', 10485760, 'h-bytes', now() - interval '3 hours', now() + interval '21 hours' from generate_series(1, 20) g;
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at) select :'ts3'::uuid, 'ms3-' || g || '-' || :'slug', 'application/pdf', 10, 'src-' || g, now() + interval '24 hours' from generate_series(1, 2000) g;
insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, created_at, expires_at) select :'ts4'::uuid, 'ms4-' || g || '-' || :'slug', 'application/pdf', 10485760, 'src-' || g, now() - interval '3 hours', now() + interval '21 hours' from generate_series(1, 512) g;
:to_app
select set_config('app.tenant_id', :'ts1', false), set_config('app.actor_type', '', false);
select s011_text(s011_hint(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'ts1', 'h-src')), '54000:source_count_1h', '[S1] the per-source COUNT cap says so (hint source_count_1h)');
select set_config('app.tenant_id', :'ts2', false);
select s011_text(s011_hint(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 1, %L)', :'ts2', 'h-bytes')), '54000:source_bytes_24h', '[S1] the per-source BYTES cap says so (hint source_bytes_24h)');
select set_config('app.tenant_id', :'ts3', false);
select s011_text(s011_hint(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 10, %L)', :'ts3', 'fresh-src')), '54000:tenant_count_1h', '[S1] the tenant COUNT cap says so (hint tenant_count_1h)');
select set_config('app.tenant_id', :'ts4', false);
select s011_text(s011_hint(format('select 1 from issue_upload_intent(%L::uuid, ''application/pdf'', 1, %L)', :'ts4', 'fresh-src')), '54000:tenant_bytes_24h', '[S1] the tenant BYTES cap says so (hint tenant_bytes_24h)');

-- the refusal is audited (the application asks at most once per source and reason per ten minutes)
select set_config('app.tenant_id', :'ts1', false);
select s011_text(s011_run(format('select record_upload_refusal(%L::uuid, ''source_count_1h'', %L)', :'ts1', 'h-src')), 'ok', '[S2] the request path records a refusal (portico_app)');
select s011_text(s011_run(format('select record_upload_refusal(%L::uuid, ''source_count_1h'', %L)', :'ts1', 'h-src')), 'ok', '[S2] and again (the database writes what it is asked for; de-duplication is the application''s)');
select s011_text(s011_run(format('select record_upload_refusal(%L::uuid, ''no_such_reason'', %L)', :'ts1', 'h-src')), 'err=22023: reason_invalid', '[S2] a reason outside the closed list is refused');
select s011_like(s011_run(format('select record_upload_refusal(%L::uuid, ''source_count_1h'', %L)', :'tb', 'h-src')), 'err=42501: tenant_mismatch%', '[S2] and only for the session''s own tenant (assert_session_tenant, not whatever else would have refused it)');
:to_priv
select s011_eq((select count(*) from audit_event where tenant_id = :'ts1'::uuid and action = 'upload.refused' and after->>'reason' = 'source_count_1h' and after->>'ip_hash' = 'h-src'), 2,
  '[S2] an audit row per call, with the reason and the source');
select s011_text((select distinct actor_type from audit_event where tenant_id = :'ts1'::uuid and action = 'upload.refused'), 'system', '[S2] written as the system');
select s011_eq((select count(*) from audit_event where tenant_id = :'tb'::uuid and action = 'upload.refused'), 0, '[S2] and nothing was written for the other tenant');

-- the scanner finds the tenants that have pending documents, in one call, and leaves the session's tenant setting as it found it
:to_scanner
select set_config('app.tenant_id', :'ta', false);
select s011_true((select count(*) from list_tenants_with_pending() where tenant_id = :'ta'::uuid) = 1, '[S3] a tenant with a pending document is listed');
select s011_true((select count(*) from list_tenants_with_pending() where tenant_id = :'ts1'::uuid) = 0, '[S3] a tenant with none is not');
select s011_text(current_setting('app.tenant_id'), :'ta', '[S3] and the caller''s tenant setting is exactly what it was');
select set_config('app.tenant_id', '', false);
select s011_true((select count(*) from list_tenants_with_pending() where tenant_id = :'ta'::uuid) = 1, '[S3] with NO tenant in the session it still lists them');
select s011_true((select count(*) from list_tenants_with_pending() where tenant_id = :'ts1'::uuid) = 0, '[S3] and, seeing EVERY tenant, it still lists only those with a pending document');
select s011_text(coalesce(nullif(current_setting('app.tenant_id'), ''), 'none'), 'none', '[S3] and leaves the session tenantless');
:to_app
select s011_like(s011_run('select * from list_tenants_with_pending()'), 'err=42501%', '[S3] the request path cannot ask which tenants have pending files');
:to_priv
-- The SECOND wall of the tenant list, on its own: a login that is not portico_scanner but holds EXECUTE is refused inside the function.
select 's011_probe_' || substr(md5(current_database()), 1, 10) as probe \gset
select format('create role %I nologin', :'probe') where not exists (select 1 from pg_roles where rolname = :'probe') \gexec
grant usage on schema public to :"probe";
grant execute on function list_tenants_with_pending() to :"probe";
set session authorization :"probe";
select s011_like(s011_run('select * from list_tenants_with_pending()'), 'err=42501: scanner_only%', '[S3] a session that logged in as anything but portico_scanner is refused INSIDE the tenant list too, even holding EXECUTE');
:to_priv
revoke execute on function list_tenants_with_pending() from :"probe";
revoke usage on schema public from :"probe";
drop role :"probe";
select s011_true((select i.indnkeyatts = 2 and i.indnatts = 4 from pg_index i where i.indexrelid = to_regclass('upload_intent_quota_idx')),
  '[S4] the quota index is (tenant_id, created_at) INCLUDING (ip_hash, max_bytes): the counts are answered from the index alone');

-- ===========================================================================
-- [O] Round 3 amendment (docs/reviews/W2.2-round3.md item 1): the scanner-only functions refuse what only a bug or a hostile caller would send.
-- ===========================================================================
:to_priv
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
:to_scanner
select s011_text((select checksum from list_pending_documents(:'ta'::uuid) where storage_key = 'j-fld-' || :'slug'), repeat('b', 64),
  '[P1] the scan queue carries the checksum stored at upload, so the worker can compare it with what it scans');
select s011_text(s011_run(format('select 1 from list_unconsumed_upload_keys(%L::uuid, interval ''0'')', :'ta')), 'ok',
  '[O1] (control) the sweep list with an interval of zero is allowed');
select s011_like(s011_run(format('select 1 from list_unconsumed_upload_keys(%L::uuid, interval ''-1 hour'')', :'ta')), 'err=22023: invalid_interval%',
  '[O1] a NEGATIVE interval is refused by the list (it would list rows that have not expired)');
select s011_like(s011_run(format('select 1 from delete_unconsumed_upload_keys(%L::uuid, array[''x''], interval ''-1 hour'')', :'ta')), 'err=22023: invalid_interval%',
  '[O2] a NEGATIVE interval is refused by the sweep delete (it would remove rows that have not expired)');
select s011_text(s011_run(format('select 1 from delete_unconsumed_upload_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1000) g), interval ''0'')', :'ta')), 'ok',
  '[O3] (control) a list of exactly 1000 keys is accepted by the sweep delete');
select s011_like(s011_run(format('select 1 from delete_unconsumed_upload_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1001) g), interval ''0'')', :'ta')), 'err=22023: too_many_keys%',
  '[O3] 1001 keys are refused by the sweep delete');
select s011_like(s011_run(format('select 1 from known_storage_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1001) g))', :'ta')), 'err=22023: too_many_keys%',
  '[O4] 1001 keys are refused by known_storage_keys');
select s011_text(s011_run(format('select 1 from known_storage_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 1000) g))', :'ta')), 'ok',
  '[O4] (control) exactly 1000 are accepted');
:to_app
select s011_like(s011_run(format('select 1 from delete_own_unconsumed_upload_keys(%L::uuid, array(select ''k'' || g from generate_series(1, 21) g))', :'ta')), 'err=22023: too_many_keys%',
  '[O5] the request path''s own delete takes at most 20 keys (a submission names at most 20 files)');
:to_priv

-- Cleanup.
delete from tenant where slug like 's011-%';
do $post$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 's011\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $post$;
