-- Rollback for 009_business_write_split.sql: restores the 002 policies and the 002 grants.
-- WARNING: this re-opens every hole 009 closes (a business actor can update or delete its own
-- submission and documents; staff can delete submissions, rewrite their data and flip scan_status;
-- a business can delete its own record). Use only to back out a deployment problem, then re-apply 009.
begin;

drop policy if exists submission_select on submission;
drop policy if exists submission_insert on submission;
drop policy if exists submission_update on submission;
drop policy if exists submission_delete on submission;
drop policy if exists submission_insert_staff_only on submission;
drop policy if exists submission_update_staff_only on submission;
drop policy if exists submission_delete_staff_only on submission;
drop policy if exists submission_access on submission;
create policy submission_access on submission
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

drop policy if exists submission_document_select on submission_document;
drop policy if exists submission_document_insert on submission_document;
drop policy if exists submission_document_update on submission_document;
drop policy if exists submission_document_insert_staff_only on submission_document;
drop policy if exists submission_document_update_staff_only on submission_document;
drop policy if exists submission_document_delete on submission_document;
drop policy if exists submission_document_delete_staff_only on submission_document;
drop policy if exists submission_document_access on submission_document;
create policy submission_document_access on submission_document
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

-- Grants as 002 gave them: select, insert, update, delete on each.
revoke update (status, assigned_to, reviewed_by, reviewed_at) on submission from portico_app;
grant select, insert, update, delete on submission to portico_app;
revoke update (scan_status) on submission_document from portico_app;
grant select, insert, update, delete on submission_document to portico_app;
grant delete on business to portico_app;

commit;
