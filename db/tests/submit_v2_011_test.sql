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
  ('set_document_scan_status(uuid,text,text)'))
select s011_true(
  (select count(*) from expected e join pg_proc p on p.oid = to_regprocedure(e.sig)
    where p.prosecdef
      and pg_get_userbyid(p.proowner) = 'portico_definer'
      and p.proconfig @> array['search_path=pg_catalog, public, pg_temp']
      and has_function_privilege('portico_app', p.oid, 'execute')
      and not has_function_privilege('public', p.oid, 'execute')) = 6,
  '[A5] all six functions are security definer, owned by portico_definer, search_path pinned, execute to portico_app only');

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
  'ok', '[B6] a caller that makes no payload claim (null hash) gets the original back, not a conflict');
select s011_like(s011_run($q$select * from public_submit(current_setting('t11.ta')::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Idem One"}'::jsonb, null, 'idem-key-one-0123456789', null, 99, repeat('a', 64))$q$),
  'ok', '[B7] an identical replay made after the form moved on (version 99) still returns the original');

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
reset role;
update upload_intent set created_at = now() - interval '3 hours' where storage_key in (:'e_old', :'e_cons', :'e_other');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

select s011_true(:'e_old' in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '1 hour')),
  '[E1] the sweep lists an unconsumed intent older than the interval');
select s011_true(:'e_new' not in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '1 hour')),
  '[E2] it does not list a recent one');
select s011_true(:'e_cons' not in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '1 hour')),
  '[E3] it does not list a consumed one, however old');
select s011_true(:'e_other' not in (select storage_key from list_unconsumed_upload_keys(:'ta'::uuid, interval '1 hour')),
  '[E4] it does not list another tenant''s intent');
select s011_like(s011_run($q$select * from list_unconsumed_upload_keys(current_setting('t11.tb')::uuid, interval '1 hour')$q$),
  'err=42501: tenant_mismatch%', '[E5] asking for another tenant''s keys is refused outright');

select s011_like(s011_run($q$select * from delete_unconsumed_upload_keys(current_setting('t11.ta')::uuid, array[]::text[], interval '1 hour')$q$),
  'ok', '[E6] deleting an empty list is a no-op, not an error');
select count(*) as e_deleted from delete_unconsumed_upload_keys(:'ta'::uuid, array[:'e_old', :'e_new', :'e_cons', :'e_other']::text[], interval '1 hour') \gset
select s011_eq(:'e_deleted'::bigint, 1, '[E7] of four named keys only the unconsumed, old, own-tenant one is deleted (and reported)');
reset role;
select s011_eq((select count(*) from upload_intent where storage_key = :'e_old'), 0, '[E8] the old intent row is gone');
select s011_eq((select count(*) from upload_intent where storage_key in (:'e_new', :'e_cons', :'e_other')), 3, '[E8] the recent, the consumed and the other tenant''s are all still there');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);

select s011_like(s011_run($q$delete from upload_intent$q$), 'err=42501%', '[E9] portico_app still cannot delete upload_intent directly');
select set_config('app.tenant_id', '', false);
select s011_eq((select count(*) from list_tenant_ids() where tenant_id in (:'ta'::uuid, :'tb'::uuid)), 2, '[E10] with no tenant in the session list_tenant_ids lists the tenants, for the hourly sweep to walk');
select set_config('app.tenant_id', :'ta', false);
select s011_eq((select count(*) from list_tenant_ids()), 1, '[E10] with a tenant in the session it lists only that tenant');

-- ===========================================================================
-- [F] The audited scan verdict
-- ===========================================================================
reset role;
select id::text as d1 from submission_document where storage_key = :'kd' \gset
select id::text as d2 from submission_document where storage_key = :'kd2' \gset
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'pending', '[F0] the fixture document is pending');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false), set_config('app.account_id', '', false);

select s011_like(s011_run($q$update submission_document set scan_status = 'clean'$q$), 'err=42501%', '[F1] portico_app still cannot set scan_status directly');

select outcome as f_out, status as f_status from set_document_scan_status(:'d1'::uuid, 'clean', 'clamd: OK') \gset
select s011_text(:'f_out', 'applied', '[F2] pending -> clean is applied');
select s011_text(:'f_status', 'clean', '[F2] and reports the new status');
reset role;
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'clean', '[F3] the row really is clean');
select s011_eq((select count(*) from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_set'), 1, '[F4] one audit row for the applied verdict');
select s011_text((select after->>'detail' from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_set'), 'clamd: OK', '[F4] carrying the detail');
select s011_text((select actor_type from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_set'), 'system', '[F4] as a system actor');
set role portico_app;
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
reset role;
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'clean', '[F10] after every refusal the status is unchanged');
select s011_text((select scan_status from submission_document where id = :'d2'::uuid), 'pending', '[F10] and the untouched document is still pending');
select s011_eq((select count(*) from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_rejected'), 3, '[F11] every REJECTED call left an audit row (three on d1)');
select s011_text((select after->>'outcome' from audit_event where entity_id = :'d1'::uuid and action = 'document.scan_status_rejected' order by id limit 1), 'rejected_terminal', '[F11] saying why');
set role portico_app;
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

reset role;
select s011_text((select scan_status from submission_document where id = :'d1'::uuid), 'clean', '[F15] tenant A''s document was not touched by tenant B');
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);
select storage_key as kd3 from issue_upload_intent(:'ta'::uuid, 'application/pdf', 10, 'iph') \gset
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select submission_id as sid_f from public_submit(:'ta'::uuid, 'f1', '{"q":1}'::jsonb, '{"legal_name":"Verdict F"}'::jsonb, array[:'kd3']::text[], 'verdict-key-0123456789abcd', null, 3, repeat('3', 64)) \gset
reset role;
select id::text as d3 from submission_document where storage_key = :'kd3' \gset
set role portico_app;
select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', 'business', false), set_config('app.account_id', gen_random_uuid()::text, false);
select outcome as f_out from set_document_scan_status(:'d3'::uuid, 'clean') \gset
select s011_text(:'f_out', 'rejected_actor', '[F16] a business actor cannot release a file, even its own');
select set_config('app.actor_type', 'staff', false);
select outcome as f_out from set_document_scan_status(:'d3'::uuid, 'skipped', 'scanner disabled') \gset
select s011_text(:'f_out', 'applied', '[F17] a staff actor can record a verdict (skipped)');
select set_config('app.actor_type', '', false), set_config('app.account_id', '', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'ok', '[F18] a public (anonymous) session can record a verdict: the scanner runs in the upload request');
select set_config('app.tenant_id', '', false);
select s011_like(s011_run($q$select * from set_document_scan_status(gen_random_uuid(), 'clean')$q$), 'err=42501%', '[F19] with no tenant in the session the call is refused');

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

select set_config('app.tenant_id', :'ta', false), set_config('app.actor_type', '', false);
set role portico_definer;
select s011_true((select count(*) from submission_document where tenant_id = :'ta'::uuid) > 0
                 and (select count(*) from submission_document where tenant_id = :'tb'::uuid) = 0,
  '[H1] as the definer with tenant A in the session, submission_document shows tenant A rows and not one tenant B row');
select s011_eq((select count(*) from submission_document), (select count(*) from submission_document where tenant_id = :'ta'::uuid),
  '[H1] and an unfiltered read of it returns only tenant A''s rows');

update submission_document set scan_status = 'skipped';
delete from upload_intent;
reset role;
select s011_true((select count(*) from submission_document where tenant_id = :'ta'::uuid) > 0
                 and (select bool_and(scan_status = 'skipped') from submission_document where tenant_id = :'ta'::uuid),
  '[H2] an unfiltered UPDATE of submission_document by the definer changed tenant A''s documents');
select s011_true((select count(*) from submission_document where tenant_id = :'tb'::uuid) > 0
                 and (select bool_and(scan_status = 'pending') from submission_document where tenant_id = :'tb'::uuid),
  '[H2] and left tenant B''s documents pending');
select s011_eq((select count(*) from upload_intent where tenant_id = :'ta'::uuid), 0,
  '[H3] an unfiltered DELETE of upload_intent by the definer removed tenant A''s intents');
select s011_true((select count(*) from upload_intent where tenant_id = :'tb'::uuid) > 0,
  '[H3] and left every one of tenant B''s');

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
