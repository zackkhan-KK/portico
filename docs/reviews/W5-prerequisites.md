# W5 (flow 5, full export): prerequisites found before the slice starts

Source: W7 export_job coverage, 27 Nov (`w7/export-job`, 9d1d65b). These are contract findings, not yet decisions. W5 starts by turning them into a migration contract. The supervisor sequences the migration number.

1. `export_job.requested_by` is a plain foreign key. Staff of tenant A can queue a job that names a staff user from tenant B.
   - Fix: set `requested_by` from the session in a definer function (`export_request()`). It must not be a column the caller writes.
2. Staff can UPDATE any column of a job, including `status`, `storage_key` and `row_count`. Staff can also DELETE their own jobs. None of this is audited.
   - Fix: narrow the policies the same way 009 did for `submission`:
     - revoke DELETE;
     - leave no direct column UPDATE for staff;
     - only the job runner may set status, storage key and row count, through definer functions;
     - each state change writes an audit row.
3. Every staff export request and every download writes an audit row: who, what scope, and how many rows.
4. Downloads are tenant-scoped and short-lived. No `storage_key` is ever exposed to a client.
5. Role gate: the DATABASE owns it.
   - Revoke direct INSERT on `export_job` from `portico_app`. `export_request()` checks the role from the session, like `token_issue` does for claim invitations.
   - Default: `staff_admin` only, because a full export takes every record in the tenant. Check this against the proposal's role matrix when the proposal is in the repo (escalation 3).
   - The API test repeats the check, but it is not the only guard.

## Tests that W5 must rewrite
`db/tests/export_job_test.sql` (34 passes) pins today's behaviour in two tags.
- `[P1]`: a `staff_viewer` session can queue an export today. After W5, it must be refused (item 5).
- `[P2]`: a tenant-B `requested_by` is accepted today. After W5, the caller cannot set `requested_by` at all (item 1).

W5 rewrites both, red first against the current migration, and does not delete them. The gate's 2/2 kills on `export_job` carry over. Any new policy or definer function needs the same coverage, red first.
