-- Portico 009: a business actor may READ its own submission and documents. It may not write them,
-- and no application session may destroy or rewrite the evidence on them.
--
-- 002 gave submission and submission_document one FOR ALL policy each, with a business branch. A
-- FOR ALL policy's USING doubles as the write check, so a business actor holding a session could:
--   * UPDATE submission SET status = 'accepted' on its own registration (self-approval), or rewrite
--     `data` after review;
--   * DELETE its own submission, which cascades and removes staff-internal submission_note rows;
--   * rewrite, delete or insert submission_document rows on its own submission, including
--     scan_status = 'clean' on a file the scanner flagged.
-- None of it was audited. Business submissions are created by public_submit (a definer function),
-- which does not need the business branch; nothing else legitimately writes these tables as a
-- business actor.
--
-- WHAT THE DATABASE ENFORCES, AND WHAT IT DOES NOT
--   * The staff gate here is `app_actor_type() = 'staff'`. It is NOT a check of the staff ROLE:
--     staff_viewer, staff_reviewer and staff_admin all pass it. Which of them may decide a
--     submission is enforced by the endpoint, not by this migration.
--   * Foreign-key targets are not tenant-checked: a staff insert in tenant A may name a business_id
--     or form_definition_id that belongs to tenant B. A known low; not addressed here.
--
-- Design.
--   submission
--     SELECT  keeps the 002 expression (tenant, and staff or the owning business). Role-less.
--     INSERT  permissive tenant check + RESTRICTIVE staff-only check.
--     UPDATE  permissive tenant policy + RESTRICTIVE staff-only policy, AND a column grant: only
--             status, assigned_to, reviewed_by, reviewed_at may be updated by portico_app, the
--             decision columns. data, business_id, submitter_email, form_definition_id, form_version,
--             idempotency_key, submitted_at, reference and tenant_id cannot be rewritten after
--             submission, by anyone, staff included.
--     DELETE  none. The DELETE grant is revoked and no delete policy exists. A submission delete
--             cascades through referential actions that skip both grants and row-level security:
--             it would remove the submission's documents and staff-internal notes, unaudited, even
--             with DELETE revoked on those tables. Submissions are retained.
--   submission_document
--     SELECT  keeps the 002 expression. INSERT permissive tenant check + RESTRICTIVE staff-only.
--     UPDATE  none. All UPDATE is revoked: deny by default. There is no scanner yet, and any staff
--             user could otherwise flip scan_status from 'infected' to 'clean' with no audit. The
--             audited path (a definer function that enforces pending -> clean/infected/skipped and
--             writes an audit row) belongs with the attachments slice (W2.2).
--     DELETE  grant revoked, and also a permissive tenant policy + RESTRICTIVE staff-only policy, so
--             a re-granted DELETE still does not let a business remove its own evidence. Documents
--             are evidence.
--   business
--     DELETE  revoked. ON DELETE SET NULL on submission.business_id would silently detach a
--             business's submissions from it, unaudited. business UPDATE is left alone: the
--             self-service update of one's own record needs it, and W3 narrows it to an allowlist.
--
-- Policies are `to portico_app` (except the SELECT ones, which are role-less as in 002) so a
-- restrictive policy never binds portico_definer, and 008's definer_* policies are untouched. This
-- file does not mention portico_definer and grants it nothing, so it applies before and after 008.
--
-- Idempotent: policies are dropped and re-created, grants and revokes are re-stated.
--
-- ROLLBACK: db/rollback/009_down.sql (executable, idempotent, tested by db/tests/rollback_009_check.sh).
-- It re-opens every hole above; use it only to back out a deployment problem.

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

drop policy if exists submission_insert_staff_only on submission;
create policy submission_insert_staff_only on submission as restrictive for insert to portico_app
  with check (app_actor_type() = 'staff');

drop policy if exists submission_update_staff_only on submission;
create policy submission_update_staff_only on submission as restrictive for update to portico_app
  using (app_actor_type() = 'staff')
  with check (app_actor_type() = 'staff');

-- No delete policy, now or in a draft of this file: submissions are never deleted by an app session.
drop policy if exists submission_delete on submission;
drop policy if exists submission_delete_staff_only on submission;

revoke delete on submission from portico_app;
revoke update on submission from portico_app;
grant update (status, assigned_to, reviewed_by, reviewed_at) on submission to portico_app;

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

drop policy if exists submission_document_insert_staff_only on submission_document;
create policy submission_document_insert_staff_only on submission_document as restrictive for insert to portico_app
  with check (app_actor_type() = 'staff');

-- UPDATE: no policy. The grant is gone, so there is nothing for a policy to govern.
drop policy if exists submission_document_update on submission_document;
drop policy if exists submission_document_update_staff_only on submission_document;

-- DELETE: revoked below AND governed by policy, so the property does not rest on a grant alone. A
-- re-run of 002 (which grants DELETE on this table) between 002 and 009 would otherwise leave a
-- window in which a business could delete its own evidence. The restrictive policy denies every
-- non-staff actor; the permissive one scopes staff to the tenant. A restrictive policy on its own
-- would be unobservable (no permissive policy means nothing is deletable by anyone), so both exist.
drop policy if exists submission_document_delete on submission_document;
create policy submission_document_delete on submission_document for delete to portico_app
  using (tenant_id = app_tenant());

drop policy if exists submission_document_delete_staff_only on submission_document;
create policy submission_document_delete_staff_only on submission_document as restrictive for delete to portico_app
  using (app_actor_type() = 'staff');

revoke delete on submission_document from portico_app;
revoke update on submission_document from portico_app;

-- ---------------------------------------------------------------------------
-- business
-- ---------------------------------------------------------------------------
revoke delete on business from portico_app;

commit;
