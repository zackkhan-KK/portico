# Closure reviews, 28 Nov (asked for by the W8 audit of cycles 25-29)

These reviews cover only code that changed after the last SME approval.

## w5.3: b2051007..7ee78c0a (gap 26)

| Reviewer | Verdict |
| --- | --- |
| sme-database | **APPROVE** |
| sme-security | **APPROVE**, narrow |

**Proven:**
- **Tenant scope.** Every purge function filters by tenant and calls `assert_session_tenant`. `export_purge_tenants()` returns only tenant ids, under the RLS that applies to each tenant in turn.
- **Live exports are safe.** The candidate test is the same strict test as `export_download_open`. The running arm is gone, and the mark re-checks under `FOR UPDATE`.
- **Definer functions.** All 11 have search_path pinned and PUBLIC revoked.
- **The scanner's EXECUTE grants.** The scanner holds 18, and 990, DbRoleGuard and grants_990_scanner_check agree on that.
- **Rollback.** Both mechanical diffs are identical at 7ee78c0a. The retention suite counts 62 in setup.sh, CI and status.sh.

**W5.5 (W5, after the W1.3 round 2; it must land before integration step 6):**
1. **(low, security) A failed job's ZIP can stay on disk.** A job failed as `attempts_exhausted` becomes a candidate as soon as its lease ends, with no grace period (013:389,409). A stalled worker can then rename `.part` to `<job>.zip` after the job is purged, and that whole-tenant ZIP stays on disk for good.
   - Fix: give the failed arm a grace period (`now() - coalesce(lease_until, created_at) > c_grace`), or have a check named by the database also clear `<job>.zip` for failed or purged jobs.
   - Tests first, and add a mutant.
2. **(low, security) Existing volumes are refused silently.** The root marker is written only when `exports/` is created, so a volume that already has one is refused for good, and the only sign is an Information log line (IExportStore.cs:95-97,162-163; ExportPurger.cs:168-169).
   - Log the refusal at Warning.
   - Add a documented one-time step that writes the marker on an upgrade.
3. **(low, database) Sweep stale `.part` files on their own.** Today they wait for their tenant's next candidate (ExportPurger.cs:121). Either accept and document that, or have `export_purge_tenants` also return tenants that have an unpurged job with attempts > 0.
4. **(nit)** The comment at 013:478 should say the index is `(tenant_id, id)`.
5. **Recorded for later, not built here:** a batched purge mark for backlogs at 10x volume.

## w3.3a: 09c7491..e86781ee

| Reviewer | Verdict |
| --- | --- |
| sme-security | **APPROVE**. No new handlers; authz, tenant scope and injection are clean; production boot is stronger. |
| sme-frontend | **APPROVE**, narrow. The items below are carry-forwards. |

**W3.3b (W3, after w3/w8-reds):**
1. **(medium) An expired export tells a viewer it is ready.** A viewer or reviewer sees "Ready to download" with no link (staff-exports.js:86,92). Every role must see "Expired. An administrator can request a new one." Add an expired-row assertion for a non-admin.
2. **(medium) The "What you will get" card is missing.** It is the server-rendered card the spec puts in place of the removed selects, visible with JavaScript off (Exports.cshtml:27; spec E2, E9 and 9b-3). Build it, or record it as deferred with W9's agreement.
3. **(medium, F5) The f5 test reads the download as a CSV, but it is a ZIP** (tests/e2e/flows/f5-full-export.spec.ts:34). It must:
   - unzip the download;
   - assert `businesses.csv`, `submissions.csv` and `manifest.csv`;
   - check the BOM of each file;
   - reconcile the manifest counts;
   - drop "as CSV" from its name.

   Until then, F5 has no real proof.
4. **(low)** The source-literal assertions in StaffBusinessExportPagesTests are brittle; the browser spec is the proof.
5. **(low, to W9)** The spec says "ZIP of two CSV files", but the ZIP holds three, including the manifest. Also confirm that E4-E8, E11 and E12 are tracked.
