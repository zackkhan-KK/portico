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

The export_job suite (29 passes) and the gate's 2/2 kills on `export_job` carry over. Any new policy needs the same coverage, red first.
