-- Proves 009: a business actor can READ its own submission and documents but cannot WRITE them,
-- and the application role can no longer rewrite or remove the evidence on them: staff cannot
-- delete a submission (the cascade would remove its documents and internal notes past every
-- grant), cannot rewrite a submission outside the four decision columns, cannot touch
-- submission_document.scan_status or delete a document, and nobody can delete a business (which
-- would detach its submissions).
--
-- Before 009 the single FOR ALL policy on each table let a business actor, through its own
-- session, self-approve (UPDATE submission SET status = 'accepted'), delete its submission (which
-- cascades into staff-internal notes), mark a flagged file clean, and insert, rewrite or remove
-- documents; and staff could do all of that and more. Each of those is asserted refused below, and
-- each is red on the 002 policies.
--
-- The staff gate in the database is actor_type = 'staff'. It is not the staff ROLE: viewer,
-- reviewer and admin all pass it, and which of them may decide is enforced by the endpoint.
--
-- Everything runs as portico_app with the session context set the way the application sets it.
-- Nothing reads pg_policies. Every "refused" has a sibling "allowed" (staff of the same tenant), so
-- a zero or an error cannot be a broken fixture, and state is verified as the superuser after the
-- refused writes: refused means unchanged, not merely "the statement said 0".
--
-- Destructive probes (a business deleting its submission, which on the old policy cascades away the
-- submission, its note and its document) use their OWN business, submission, note and document
-- (acct3, s3, d5), so that on the old schema they cannot knock out the fixture the other
-- assertions stand on and every red is a red for its own reason.
--
-- Self-seeding under unique slugs ('ws-009-...'), pre-cleaned, removed at the end. Fixture ids are
-- handed to the dynamic SQL as settings (ws.*) because psql variables are not interpolated inside
-- statement bodies.
\set ON_ERROR_STOP on

-- Pre-clean the helpers (an interrupted earlier run may have left ws_* functions behind) as well as the
-- tenants (below).
do $pre$
declare f record;
begin
  for f in select p.oid::regprocedure as sig from pg_proc p join pg_namespace n on n.oid = p.pronamespace
           where n.nspname = 'public' and p.proname like 'ws\_%' loop
    execute 'drop function ' || f.sig;
  end loop;
end $pre$;

create or replace function ws_assert_eq(actual bigint, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from expected then
    raise exception 'FAIL % : expected %, got %', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function ws_assert_true(cond boolean, label text)
returns void language plpgsql as $fn$
begin
  if cond is not true then raise exception 'FAIL % : condition was %', label, cond; end if;
  raise notice 'pass  %', label;
end $fn$;

-- The outcome of ws_run must match a pattern, e.g. 'err=42501: %row-level security%'.
create or replace function ws_assert_text(actual text, expected_like text, label text)
returns void language plpgsql as $fn$
begin
  if actual is null or actual not like expected_like then
    raise exception 'FAIL % : expected like [%], got [%]', label, expected_like, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

-- The outcome of ws_run must be exactly N rows affected.
create or replace function ws_assert_rows(actual text, expected bigint, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from 'rows=' || expected then
    raise exception 'FAIL % : expected rows=%, got [%]', label, expected, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

-- The write changed nothing: 0 rows, or refused with 42501.
create or replace function ws_assert_blocked(actual text, label text)
returns void language plpgsql as $fn$
begin
  if actual is distinct from 'rows=0' and actual not like 'err=42501:%' then
    raise exception 'FAIL % : expected rows=0 or 42501, got [%]', label, actual;
  end if;
  raise notice 'pass  %', label;
end $fn$;

create or replace function ws_ctx(p_tenant text, p_actor text, p_account text)
returns void language plpgsql as $fn$
begin
  perform set_config('app.tenant_id',  coalesce(p_tenant, ''), false);
  perform set_config('app.actor_type', coalesce(p_actor, ''), false);
  perform set_config('app.account_id', coalesce(p_account, ''), false);
end $fn$;

-- Run a statement as the current session. Returns 'rows=N' or 'err=<sqlstate>: <message>'.
create or replace function ws_run(p_sql text)
returns text language plpgsql as $fn$
declare n bigint;
begin
  execute p_sql;
  get diagnostics n = row_count;
  return 'rows=' || n;
exception when others then
  return 'err=' || sqlstate || ': ' || sqlerrm;
end $fn$;

-- ---------------------------------------------------------------- fixture (superuser)
delete from tenant where slug like 'ws-009-%';

select 'ws-009-' || substr(md5(random()::text), 1, 10) as slug \gset
insert into tenant (slug, name) values (:'slug' || '-a', 'WS A'), (:'slug' || '-b', 'WS B');
select (select id::text from tenant where slug = :'slug' || '-a') as ta,
       (select id::text from tenant where slug = :'slug' || '-b') as tb \gset

insert into staff_user (tenant_id, email, password_hash, display_name, role) values
  (:'ta'::uuid, 'sa@ws.test', 'HASH', 'SA', 'staff_admin'),
  (:'tb'::uuid, 'sb@ws.test', 'HASH', 'SB', 'staff_admin');
insert into business_account (tenant_id, email, status) values
  (:'ta'::uuid, 'acct1@ws.test', 'active'),
  (:'ta'::uuid, 'acct2@ws.test', 'active'),
  (:'ta'::uuid, 'acct3@ws.test', 'active'),
  (:'ta'::uuid, 'acct4@ws.test', 'active'),
  (:'tb'::uuid, 'acctb@ws.test', 'active');
insert into business (tenant_id, account_id, legal_name)
select a.tenant_id, a.id, 'WS biz ' || a.email from business_account a where a.email like '%@ws.test';
insert into form_definition (tenant_id, key, version, title, schema) values
  (:'ta'::uuid, 'ws', 1, 'WS', '{}'), (:'tb'::uuid, 'ws', 1, 'WS', '{}');
insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
select b.tenant_id, b.id, f.id, 1, '{"k":"original"}'
from business b join form_definition f on f.tenant_id = b.tenant_id and f.key = 'ws'
where b.legal_name like 'WS biz %';

select (select id::text from staff_user where email = 'sa@ws.test')                  as sa,
       (select id::text from business_account where email = 'acct1@ws.test')         as acct1,
       (select id::text from business_account where email = 'acct2@ws.test')         as acct2,
       (select id::text from business_account where email = 'acct3@ws.test')         as acct3,
       (select id::text from business_account where email = 'acct4@ws.test')         as acct4,
       (select id::text from business where legal_name = 'WS biz acct1@ws.test')     as b1,
       (select id::text from form_definition where tenant_id = :'ta'::uuid and key = 'ws') as f1,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'WS biz acct1@ws.test')                                as s1,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'WS biz acct2@ws.test')                                as s2,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'WS biz acct3@ws.test')                                as s3,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'WS biz acct4@ws.test')                                as s4,
       (select s.id::text from submission s join business b on b.id = s.business_id
         where b.legal_name = 'WS biz acctb@ws.test')                                as sb,
       gen_random_uuid()::text                                                       as snew \gset

-- Staff-internal notes (what a cascading delete would destroy), and the documents:
--   d1 s1 flagged by the scanner (a business must not mark it clean)   d2 s2 (column-grant probe)
--   d3 tenant B                                                        d4 s2 (bystander)
--   d5 s3 (destructive probe, acct3)                                   d6 s2 (staff delete probe)
insert into submission_note (tenant_id, submission_id, author_id, body, visibility) values
  (:'ta'::uuid, :'s1'::uuid, :'sa'::uuid, 'WS INTERNAL ONLY 1', 'internal'),
  (:'ta'::uuid, :'s3'::uuid, :'sa'::uuid, 'WS INTERNAL ONLY 3', 'internal');
insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status) values
  (:'ta'::uuid, :'s1'::uuid, 'd1.pdf', 'application/pdf', 10, :'slug' || '-d1', 'sum-d1', 'infected'),
  (:'ta'::uuid, :'s2'::uuid, 'd2.pdf', 'application/pdf', 10, :'slug' || '-d2', 'sum-d2', 'pending'),
  (:'tb'::uuid, :'sb'::uuid, 'd3.pdf', 'application/pdf', 10, :'slug' || '-d3', 'sum-d3', 'pending'),
  (:'ta'::uuid, :'s2'::uuid, 'd4.pdf', 'application/pdf', 10, :'slug' || '-d4', 'sum-d4', 'pending'),
  (:'ta'::uuid, :'s3'::uuid, 'd5.pdf', 'application/pdf', 10, :'slug' || '-d5', 'sum-d5', 'pending'),
  (:'ta'::uuid, :'s2'::uuid, 'd6.pdf', 'application/pdf', 10, :'slug' || '-d6', 'sum-d6', 'pending');
select (select id::text from submission_document where storage_key = :'slug' || '-d1') as d1,
       (select id::text from submission_document where storage_key = :'slug' || '-d2') as d2,
       (select id::text from submission_document where storage_key = :'slug' || '-d3') as d3,
       (select id::text from submission_document where storage_key = :'slug' || '-d4') as d4,
       (select id::text from submission_document where storage_key = :'slug' || '-d5') as d5,
       (select id::text from submission_document where storage_key = :'slug' || '-d6') as d6 \gset

select set_config('ws.ta', :'ta', false), set_config('ws.tb', :'tb', false),
       set_config('ws.s1', :'s1', false), set_config('ws.s2', :'s2', false), set_config('ws.s3', :'s3', false),
       set_config('ws.sb', :'sb', false), set_config('ws.snew', :'snew', false),
       set_config('ws.b1', :'b1', false), set_config('ws.f1', :'f1', false),
       set_config('ws.d1', :'d1', false), set_config('ws.d2', :'d2', false), set_config('ws.d3', :'d3', false),
       set_config('ws.d4', :'d4', false), set_config('ws.d5', :'d5', false), set_config('ws.d6', :'d6', false),
       set_config('ws.sa', :'sa', false), set_config('ws.slug', :'slug', false);

-- ================================================================ [A] READS (portico_app)
-- The business keeps reading its own submission and documents: the positive controls that make
-- every "refused" below mean something.
set role portico_app;

select ws_ctx(:'ta', 'staff', '');
select ws_assert_eq((select count(*) from submission where id in (:'s1'::uuid, :'s2'::uuid, :'s3'::uuid, :'s4'::uuid)), 4, '[A1] staff of tenant A reads its four submissions');
select ws_assert_eq((select count(*) from submission where id = :'sb'::uuid), 0, '[A2] staff of tenant A reads no tenant B submission');
select ws_assert_eq((select count(*) from submission_document where id in (:'d1'::uuid, :'d2'::uuid, :'d4'::uuid, :'d5'::uuid, :'d6'::uuid)), 5, '[A3] staff of tenant A reads its five documents');
select ws_ctx(:'tb', 'staff', '');
select ws_assert_eq((select count(*) from submission where id in (:'s1'::uuid, :'s2'::uuid, :'s3'::uuid)), 0, '[A4] staff of tenant B reads no tenant A submission');
select ws_assert_eq((select count(*) from submission where id = :'sb'::uuid), 1, '[A5] staff of tenant B reads its own submission');
select ws_ctx(:'ta', 'business', :'acct1');
select ws_assert_eq((select count(*) from submission where id = :'s1'::uuid), 1, '[A6] business reads its own submission');
select ws_assert_eq((select count(*) from submission where id in (:'s2'::uuid, :'s3'::uuid, :'sb'::uuid)), 0, '[A7] business reads no one else''s submission');
select ws_assert_eq((select count(*) from submission_document where id = :'d1'::uuid), 1, '[A8] business reads its own document');
select ws_assert_eq((select count(*) from submission_document where id in (:'d2'::uuid, :'d3'::uuid, :'d5'::uuid)), 0, '[A9] business reads no one else''s document');
select ws_ctx(:'ta', 'business', :'acct2');
select ws_assert_eq((select count(*) from submission where id = :'s2'::uuid), 1, '[A10] a second business reads its own submission');
select ws_assert_eq((select count(*) from submission_document where id in (:'d2'::uuid, :'d4'::uuid, :'d6'::uuid)), 3, '[A11] a second business reads its own three documents');
select ws_assert_eq((select count(*) from submission where id = :'s1'::uuid), 0, '[A12] a second business does not read the first''s submission');
select ws_ctx(:'ta', 'none', '');
select ws_assert_eq((select count(*) from submission where id in (:'s1'::uuid, :'s2'::uuid, :'s3'::uuid)), 0, '[A13] an anonymous actor reads no submission');
select ws_assert_eq((select count(*) from submission_document where id in (:'d1'::uuid, :'d2'::uuid)), 0, '[A14] an anonymous actor reads no document');

-- ================================================================ [B] BUSINESS AND ANONYMOUS WRITES
-- acct1: probes that do not remove rows.
select ws_ctx(:'ta', 'business', :'acct1');

select ws_run($q$update submission set status = 'accepted' where id = current_setting('ws.s1')::uuid$q$) as r \gset
select ws_assert_rows(:'r', 0, '[B1] a business cannot approve its own submission');
select ws_run($q$update submission set data = '{"k":"rewritten"}' where id = current_setting('ws.s1')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B2] a business cannot rewrite its own submission data (42501, column grant)');
select ws_run($q$update submission set status = 'declined'$q$) as r \gset
select ws_assert_rows(:'r', 0, '[B3] an unconditioned UPDATE by a business touches no submission');
select ws_run($q$insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
                 values (current_setting('ws.ta')::uuid, current_setting('ws.b1')::uuid, current_setting('ws.f1')::uuid, 1, '{}')$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: %row-level security%', '[B6] a business cannot insert a submission (42501, row-level security)');

select ws_run($q$update submission_document set scan_status = 'clean' where id = current_setting('ws.d1')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B7] a business cannot mark its own flagged document clean (42501, no UPDATE grant)');
select ws_run($q$update submission_document set scan_status = 'clean'$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B8] an unconditioned UPDATE by a business of any document is refused (42501)');
select ws_run($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                 values (current_setting('ws.ta')::uuid, current_setting('ws.s1')::uuid, 'x.pdf', 'application/pdf', 1,
                         current_setting('ws.slug') || '-ins-biz', 'x')$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: %row-level security%', '[B10] a business cannot insert a document onto its own submission (42501, row-level security)');
select ws_run($q$update submission_document set checksum = 'forged' where id = current_setting('ws.d1')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B11] a business cannot rewrite its own document''s checksum (42501, column grant)');

-- Anonymous actors, with a tenant in the session (the public submit flow's shape). Already refused
-- before 009; these are regression guards for the split.
select ws_ctx(:'ta', 'none', '');
select ws_run($q$insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
                 values (current_setting('ws.ta')::uuid, current_setting('ws.b1')::uuid, current_setting('ws.f1')::uuid, 1, '{}')$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: %row-level security%', '[B12] an anonymous actor cannot insert a submission (42501, row-level security)');
select ws_run($q$update submission set status = 'accepted'$q$) as r \gset
select ws_assert_rows(:'r', 0, '[B13] an anonymous actor updates no submission');
select ws_run($q$delete from submission$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B14] an anonymous actor cannot delete a submission (42501, no DELETE grant)');
select ws_run($q$update submission_document set scan_status = 'clean'$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B15] an anonymous actor cannot update a document (42501)');
select ws_run($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                 values (current_setting('ws.ta')::uuid, current_setting('ws.s1')::uuid, 'x.pdf', 'application/pdf', 1,
                         current_setting('ws.slug') || '-ins-none', 'x')$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: %row-level security%', '[B16] an anonymous actor cannot insert a document (42501, row-level security)');
select ws_run($q$delete from submission_document$q$) as r \gset
select ws_assert_blocked(:'r', '[B17] an anonymous actor removes no document');

-- acct3: the destructive probes, on rows nothing else depends on.
select ws_ctx(:'ta', 'business', :'acct3');
select ws_run($q$delete from submission_document where id = current_setting('ws.d5')::uuid$q$) as r \gset
select ws_assert_blocked(:'r', '[B9] a business cannot remove its own document (0 rows, or 42501)');
select ws_run($q$delete from submission where id = current_setting('ws.s3')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B4] a business cannot delete its own submission (42501, no DELETE grant)');
-- acct4: the unconditioned delete, on a business of its own (on the old policy acct3's delete above
-- would already have removed s3, and this one would have nothing left to show).
select ws_ctx(:'ta', 'business', :'acct4');
select ws_run($q$delete from submission$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[B5] an unconditioned DELETE by a business is refused (42501)');

-- Nothing the business and anonymous probes aimed at changed. Superuser's view.
reset role;
select ws_assert_true((select status = 'submitted' and data = '{"k":"original"}'::jsonb from submission where id = :'s1'::uuid),
                      '[V1] submission s1 is unchanged: still submitted, data not rewritten');
select ws_assert_true((select count(*) = 1 from submission where id = :'s3'::uuid)
                      and (select count(*) = 1 from submission_note where submission_id = :'s3'::uuid and body = 'WS INTERNAL ONLY 3'),
                      '[V2] the business''s submission and its staff-internal note are still there');
select ws_assert_true((select scan_status = 'infected' and checksum = 'sum-d1' from submission_document where id = :'d1'::uuid),
                      '[V3] document d1 is unchanged: still infected, checksum intact');
select ws_assert_eq((select count(*) from submission_document where id = :'d5'::uuid), 1, '[V4] the business''s document d5 is still there');
select ws_assert_eq((select count(*) from submission_document where storage_key like :'slug' || '-ins-%'), 0,
                    '[V5] no document was inserted by a business or anonymous actor');
select ws_assert_eq((select count(*) from submission where tenant_id = :'ta'::uuid), 4, '[V6] tenant A still has exactly its four submissions');

-- ================================================================ [C] STAFF: allowed, and the limits that remain
set role portico_app;
select ws_ctx(:'ta', 'staff', '');

select ws_run($q$update submission set status = 'in_review' where id = current_setting('ws.s1')::uuid$q$) as r \gset
select ws_assert_rows(:'r', 1, '[C1] staff can update a submission''s status');
-- Exactly the columns a decision writes (W4.1): status, assigned_to, reviewed_by, reviewed_at.
select ws_run($q$update submission set status = 'in_review', assigned_to = current_setting('ws.sa')::uuid,
                 reviewed_by = current_setting('ws.sa')::uuid, reviewed_at = now()
                 where id = current_setting('ws.s1')::uuid$q$) as r \gset
select ws_assert_rows(:'r', 1, '[C1b] staff can update status, assigned_to, reviewed_by and reviewed_at together');
-- There is no scanner yet: any staff user could flip infected to clean, unaudited. Deny by default.
select ws_run($q$update submission_document set scan_status = 'clean' where id = current_setting('ws.d1')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[C2] staff cannot update a document''s scan_status (42501, no UPDATE grant)');
select ws_run($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                 values (current_setting('ws.ta')::uuid, current_setting('ws.s1')::uuid, 'ok.pdf', 'application/pdf', 1,
                         current_setting('ws.slug') || '-ins-staff', 'x')$q$) as r \gset
select ws_assert_rows(:'r', 1, '[C3] staff can insert a document onto a tenant A submission');
select ws_run($q$insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
                 values (current_setting('ws.tb')::uuid, current_setting('ws.sb')::uuid, 'x.pdf', 'application/pdf', 1,
                         current_setting('ws.slug') || '-ins-x', 'x')$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: %row-level security%', '[C4] staff of tenant A cannot insert a document for tenant B (42501, row-level security)');
select ws_run($q$insert into submission (id, tenant_id, business_id, form_definition_id, form_version, data)
                 values (current_setting('ws.snew')::uuid, current_setting('ws.ta')::uuid, current_setting('ws.b1')::uuid,
                         current_setting('ws.f1')::uuid, 1, '{}')$q$) as r \gset
select ws_assert_rows(:'r', 1, '[C5] staff can insert a submission in its own tenant');
select ws_run($q$insert into submission (tenant_id, business_id, form_definition_id, form_version, data)
                 values (current_setting('ws.tb')::uuid, current_setting('ws.b1')::uuid, current_setting('ws.f1')::uuid, 1, '{}')$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: %row-level security%', '[C6] staff of tenant A cannot insert a submission for tenant B (42501, row-level security)');
select ws_run($q$update submission set tenant_id = current_setting('ws.tb')::uuid where id = current_setting('ws.s2')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[C7] staff cannot re-home a submission to tenant B (42501, column grant)');

-- The columns the application role may not rewrite on a document, whoever the actor is. Staff of
-- the document's own tenant is the strongest actor there is, so what stops it is the column grant.
do $t$
declare c text; r text;
begin
  foreach c in array array['checksum', 'storage_key', 'filename', 'content_type', 'tenant_id', 'submission_id', 'uploaded_at', 'byte_size'] loop
    r := ws_run(format('update submission_document set %I = %I where id = current_setting(''ws.d2'')::uuid', c, c));
    perform ws_assert_text(r, 'err=42501: permission denied%',
                           format('[C8 %s] staff cannot update submission_document.%s (column grant, 42501)', c, c));
  end loop;
end $t$;
select ws_run($q$delete from submission_document where id = current_setting('ws.d6')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[C9] staff cannot remove a document (the DELETE grant is revoked, 42501)');
-- A submission delete cascades through referential actions, which skip grants and row-level
-- security: it would remove the submission's documents and staff-internal notes, unaudited.
select ws_run($q$delete from submission where id = current_setting('ws.s3')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[C10] staff cannot delete a submission (42501, no DELETE grant)');

-- The tenant boundary on writes, with no WHERE clause, so only the write policies are in the way.
select ws_ctx(:'tb', 'staff', '');
select ws_run($q$update submission set status = 'in_review'$q$) as r \gset
select ws_assert_rows(:'r', 1, '[C11] an unconditioned UPDATE by tenant B staff touches only tenant B''s submission');
select ws_run($q$update submission_document set scan_status = 'skipped'$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[C12] an unconditioned UPDATE of documents by staff is refused (42501)');
select ws_run($q$delete from submission$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[C13] an unconditioned DELETE of submissions by staff is refused (42501)');

-- Staff cannot rewrite a submission outside the four decision columns, after review or ever.
select ws_ctx(:'ta', 'staff', '');
do $t$
declare c text; r text;
begin
  foreach c in array array['data', 'business_id', 'submitter_email', 'form_definition_id', 'form_version', 'idempotency_key', 'submitted_at', 'reference', 'tenant_id'] loop
    r := ws_run(format('update submission set %I = %I where id = current_setting(''ws.s2'')::uuid', c, c));
    perform ws_assert_text(r, 'err=42501: permission denied%',
                           format('[C14 %s] staff cannot update submission.%s (column grant, 42501)', c, c));
  end loop;
end $t$;

-- Nobody deletes a business: ON DELETE SET NULL on submission.business_id would detach its
-- submissions from it, unaudited. (business UPDATE is deliberately untouched here: W3 narrows it.)
select ws_run($q$delete from business where id = current_setting('ws.b1')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[D1] staff cannot delete a business (42501, no DELETE grant)');
select ws_ctx(:'ta', 'business', :'acct1');
select ws_run($q$delete from business where id = current_setting('ws.b1')::uuid$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[D2] a business cannot delete its own record (42501, no DELETE grant)');
select ws_ctx(:'ta', 'none', '');
select ws_run($q$delete from business$q$) as r \gset
select ws_assert_text(:'r', 'err=42501: permission denied%', '[D3] an anonymous actor cannot delete a business (42501)');

reset role;
select ws_assert_true((select status = 'in_review' from submission where id = :'s1'::uuid)
                      and (select count(*) = 3 from submission where id in (:'s2'::uuid, :'s3'::uuid, :'s4'::uuid) and status = 'submitted'),
                      '[V7] only the intended tenant A submission changed status');
select ws_assert_true((select scan_status = 'infected' from submission_document where id = :'d1'::uuid)
                      and (select count(*) = 3 from submission_document where id in (:'d2'::uuid, :'d4'::uuid, :'d6'::uuid) and scan_status = 'pending'),
                      '[V8] no document''s scan_status changed: d1 is still infected, the others still pending');
select ws_assert_eq((select count(*) from submission where tenant_id = :'ta'::uuid), 5, '[V9] the refused deletes left all five tenant A submissions in place (four fixtures and one staff insert)');
select ws_assert_eq((select count(*) from submission_document where id = :'d6'::uuid), 1, '[V10] the refused document delete left d6 in place');
select ws_assert_true((select count(*) = 1 from submission where id = :'s3'::uuid)
                      and (select count(*) = 1 from submission_note where submission_id = :'s3'::uuid and body = 'WS INTERNAL ONLY 3')
                      and (select count(*) = 1 from submission_document where id = :'d5'::uuid),
                      '[V11] after the refused staff delete, s3 still has its internal note and its document');
select ws_assert_true((select count(*) = 1 from business where id = :'b1'::uuid)
                      and (select business_id = :'b1'::uuid from submission where id = :'s1'::uuid),
                      '[V12] after the refused business deletes, the business exists and its submission is still attached');
select ws_assert_true((select data = '{"k":"original"}'::jsonb and business_id = :'b1'::uuid from submission where id = :'s1'::uuid)
                      and (select status = 'in_review' and reviewed_by = :'sa'::uuid and reviewed_at is not null and assigned_to = :'sa'::uuid
                           from submission where id = :'s1'::uuid),
                      '[V13] the decision columns changed and the data columns did not');

-- ================================================================ [E] DELETE on submission_document: the POLICIES, with the grant restored
-- The DELETE grant is revoked, so everything above is refused at the grant. A re-run of 002 would
-- grant DELETE again; this section grants it back INSIDE A TRANSACTION (rolled back at the end, and
-- on any failure) and checks that the policies alone still hold the line.
begin;
grant delete on submission_document to portico_app;
set role portico_app;

select ws_ctx(:'ta', 'business', :'acct1');
select ws_run($q$delete from submission_document$q$) as r \gset
select ws_assert_rows(:'r', 0, '[E1] with DELETE granted, a business still removes no document (the restrictive staff-only policy)');
select ws_ctx(:'ta', 'none', '');
select ws_run($q$delete from submission_document$q$) as r \gset
select ws_assert_rows(:'r', 0, '[E2] with DELETE granted, an anonymous actor still removes no document');
select ws_ctx(:'tb', 'staff', '');
select ws_run($q$delete from submission_document$q$) as r \gset
select ws_assert_rows(:'r', 1, '[E3] with DELETE granted, an unconditioned DELETE by tenant B staff removes only tenant B''s one document');
select ws_ctx(:'ta', 'staff', '');
select ws_run($q$delete from submission_document where id = current_setting('ws.d6')::uuid$q$) as r \gset
select ws_assert_rows(:'r', 1, '[E4] with DELETE granted, staff of tenant A removes a tenant A document (the policies are not simply closed)');

reset role;
rollback;

-- ---------------------------------------------------------------- cleanup (superuser)
delete from tenant where slug in (:'slug' || '-a', :'slug' || '-b');
drop function ws_run(text);
drop function ws_ctx(text, text, text);
drop function ws_assert_blocked(text, text);
drop function ws_assert_rows(text, bigint, text);
drop function ws_assert_text(text, text, text);
drop function ws_assert_true(boolean, text);
drop function ws_assert_eq(bigint, bigint, text);
