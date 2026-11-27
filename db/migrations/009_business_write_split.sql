-- Portico 009: a business actor may READ its own submission and documents. It may not write them.
--
-- 002 gave submission and submission_document one FOR ALL policy each, with a business branch. A
-- FOR ALL policy's USING doubles as the write check, so a business actor holding a session could:
--   * UPDATE submission SET status = 'accepted' on its own registration (self-approval), or rewrite
--     `data` after review;
--   * DELETE its own submission, which cascades and removes staff-internal submission_note rows;
--   * rewrite, delete or insert submission_document rows on its own submission, including
--     scan_status = 'clean' on a file the scanner flagged.
-- None of it was audited. Business submissions are created by public_submit (a definer function),
-- which does not need the business branch; nothing else legitimately writes these two tables as a
-- business actor.
--
-- Design. Per-command policies, all except SELECT scoped `to portico_app`:
--   * SELECT keeps the 002 expression: tenant, and staff or the owning business. Role-less, as before.
--   * INSERT / UPDATE / DELETE: a PERMISSIVE policy scopes the write to the session's tenant, and a
--     RESTRICTIVE policy requires app_actor_type() = 'staff'. Each carries one rule, so each is
--     load-bearing and each is tested: with the permissive one neutered a staff member can write
--     across tenants; with the restrictive one neutered a business or anonymous actor can write.
--     A permissive policy added later cannot widen what the restrictive one denies.
--   * `to portico_app` keeps these off portico_definer (008). public_submit runs as the definer and
--     keeps its own definer_* policies; this file does not touch them and does not depend on
--     portico_definer existing, so it applies before and after 008.
--
-- submission_document additionally:
--   * DELETE is revoked from portico_app (no delete policy is created: there is nothing to apply it
--     to). Documents are retained by the platform, not removed by an app session.
--   * UPDATE is narrowed to the one column the scanner path needs, scan_status. checksum,
--     storage_key, filename, content_type, byte_size and tenant_id can no longer be rewritten by the
--     application role, whoever the actor is.
--
-- Idempotent: policies are dropped and re-created, grants are re-stated.

begin;

-- ---------------------------------------------------------------------------
-- submission
-- ---------------------------------------------------------------------------
drop policy if exists submission_access on submission;
drop policy if exists submission_select on submission;
create policy submission_select on submission for select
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

drop policy if exists submission_insert on submission;
create policy submission_insert on submission for insert to portico_app
  with check (tenant_id = app_tenant());

drop policy if exists submission_update on submission;
create policy submission_update on submission for update to portico_app
  using (tenant_id = app_tenant())
  with check (tenant_id = app_tenant());

drop policy if exists submission_delete on submission;
create policy submission_delete on submission for delete to portico_app
  using (tenant_id = app_tenant());

drop policy if exists submission_insert_staff_only on submission;
create policy submission_insert_staff_only on submission as restrictive for insert to portico_app
  with check (app_actor_type() = 'staff');

drop policy if exists submission_update_staff_only on submission;
create policy submission_update_staff_only on submission as restrictive for update to portico_app
  using (app_actor_type() = 'staff')
  with check (app_actor_type() = 'staff');

drop policy if exists submission_delete_staff_only on submission;
create policy submission_delete_staff_only on submission as restrictive for delete to portico_app
  using (app_actor_type() = 'staff');

-- ---------------------------------------------------------------------------
-- submission_document
-- ---------------------------------------------------------------------------
drop policy if exists submission_document_access on submission_document;
drop policy if exists submission_document_select on submission_document;
create policy submission_document_select on submission_document for select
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

drop policy if exists submission_document_insert on submission_document;
create policy submission_document_insert on submission_document for insert to portico_app
  with check (tenant_id = app_tenant());

drop policy if exists submission_document_update on submission_document;
create policy submission_document_update on submission_document for update to portico_app
  using (tenant_id = app_tenant())
  with check (tenant_id = app_tenant());

drop policy if exists submission_document_insert_staff_only on submission_document;
create policy submission_document_insert_staff_only on submission_document as restrictive for insert to portico_app
  with check (app_actor_type() = 'staff');

drop policy if exists submission_document_update_staff_only on submission_document;
create policy submission_document_update_staff_only on submission_document as restrictive for update to portico_app
  using (app_actor_type() = 'staff')
  with check (app_actor_type() = 'staff');

revoke delete on submission_document from portico_app;
revoke update on submission_document from portico_app;
grant update (scan_status) on submission_document to portico_app;

commit;
