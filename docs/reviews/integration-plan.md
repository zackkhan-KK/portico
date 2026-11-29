# Integration plan: landing W1.1b and everything behind it (27 Nov)

Owner-gated: step 1 starts only after the owner runs or approves `git -C /private/tmp/w1.1b-run3 merge main`. No branch that carries W1.1b lands on main before that.

The supervisor reproduces every step on a trial merge before merging:
- setup.sh twice, with suites exact;
- migrate-twice;
- the gate;
- dotnet forward and reverse;
- the served ledger with accounts and `CI=true`.

Each step regenerates the skip ledger, and the diff is reviewed.

## Merge inputs and what each still needs (W8 audit, 27 Nov)

Earlier STATUS blocks called every branch below "approved". That was false. A branch is approved only when a dated review file names the reviewer, the sha and the verdict.

| Branch | Merge at | Reviews of record at that sha | Still needed |
| --- | --- | --- | --- |
| w1.1b | 212465d, then merged with main | database APPROVE (W5.1-round2.md); **security APPROVE at 212465d (round 5)**; QA REJECT narrow (round 5: no evidence on a tree merged with main) | the owner's merge of main, then W1's one evidence commit (W1.1b-round5.md) |
| w1.1c | ce6bcd2 | see W1.1c-round2.md and W5.1-round2.md | the merge conditions in step 2 |
| w1.1e | after W1.1e.1 | round 2 REJECT narrow (de6254d) | W1.1e.1 (re-cut, ruling 11(c)), then a security review of only that diff |
| **w1.1e.2** (carries w1.1e 041f368f) | **e3a7b8e2** (W1.1e.3 on top of 2d5c0a9a: tests, mutants and README only) | security and QA APPROVE narrow (round 1); **round-2 closure: all 7 MET, APPROVE** (W1.1e.2-round1.md); W1.1e.3 accepted by the supervisor (48/48 mutants, 708/708 forward and reverse) | merge w1.1e.2 instead of w1.1e. At the merge with main, conditions **I1** (real SameOriginWrites, a 6-case table), **I2** (real upload endpoint: N rows, then 429 with no rows, no DB connection, no drain) **I3** (W6's plain-HTTP Caddy tier, form pages included) and **I4** (deploy check-config refuses Testing), all from W1.1e.2-round1.md |
| w2.4-scanner | **2a18decf** (W2.8 security APPROVE narrow + W2.8.1 accepted, W2.8-round1.md); W2.9 (pilot-blocking for the scanner) and W2.10 (gap 27) follow on the same branch | database APPROVE and security APPROVE with conditions (round 5); **QA round-5 closure APPROVE**; gap 22 security APPROVE (round 6) | the gap 21c rework (W2.4-21c-round1.md: security and QA REJECT narrow), then the step-4 merge train |
| w5.1 | 895b78e, plus gap 23 after review | api and security APPROVE (round 3); **database APPROVE (round 4, closure)** | review of gap 23 (94bd965) when W1 hands it back; merge to-dos in W5.1-round4.md (the definer column pin; re-measure definer_008 and sessions_010) |
| w3.2 → **w3.3a** | **e86781ee** (W3.3a on w3.2 bab2a6a: the export page's labels and dropdowns, for the demo) | **round 2 APPROVE** (security, QA, a11y/frontend); the 5 pre-merge items checked by the supervisor; W3.3a accepted by the supervisor (W9's words; the request body is unchanged). OPEN: one default-order dotnet run had 8 timeouts in `BusinessPageRound1bTests` (rerun green). That counts as a failure until the integration reproduction is clean | step 5: main's serve-app guard lines kept; branch scripts mark their containers; two clean served runs on the merged tree |
| w5.2 → **w5.3** | **7ee78c0a** (W5.4 on top of 93b88c7d; w5.3 carries w5.2 4c476e70; base 81bba6b) | w5.2: **database APPROVE (round 2)**, security APPROVE (round 1). w5.3: database+security APPROVE narrow (round 1); 7 follow-ups **checked by the supervisor 27 Nov** (W5.3-round1.md) | step 6, after step 4; merge w5.3, not w5.2. Compare its MERGE-RESOLUTIONS.md with this plan; its measured counts replace the plan's (portico_app 13, **scanner 18**, **S1a 46**, S4c 36, S5c 23, export_job 122, export_worker_013 106, **export_retention_013 62**). 013 edited in place: a database that applied an earlier 013 re-runs it |

## Order

**Changed 27 Nov (W8 audit finding 2):** gate-grants (formerly step 7) is re-baselined and merged right AFTER step 1. That way the new 011 and 012 functions land under grant and EXECUTE mutation, not after it.
1. **W1.1b** (w1.1b 212465d, merged with main).
   - `TenantPageModel` uses `RequestDb.EstablishAnonymousAsync` (the one-line edit).
   - `git rm tests/.../ReversibleTestFramework.cs`. Main's `ClassOrder.cs` is the single test framework, driven by `PORTICO_TEST_CLASS_ORDER`.
   - Drop `StaffLogoutEndpoints` in favour of W1.1b's revoking logout, and keep W4's same-origin guard on it.
   - The ledger flips W4.2's business-actor rows and the replay-after-logout test to pinned passes (PILOT-READINESS gap 19). This is a merge condition.
2. **W1.1c** (w1.1c ce6bcd2): the merge conditions in `W5.1-round2.md`, bottom section:
   - the ledger rename `claim-invite` → `claim-invitations`;
   - the authz cells served;
   - the stale comment;
   - HTTP/2 labelled unverified;
   - `Connection: close` on the 413;
   - `Http:BodyLimits:/api/public/submissions=262144`.
   - Take main's `EmptyPasswordTests.cs`? No: take W1.1c's whole file, which is a superset.
3. **W1.1e** (gap 18; w1.1e 2b960c5, QA and security APPROVE). Before or with step 4 (W2), as a W1.1e round 2, required by security:
   - the `/register` default drops from `2 × PerClient` to a fixed 4, with the upload POST prefix at 2 via `Limits`;
   - a global in-flight ceiling on uploads (about 16, shed with 503);
   - limits above the App pool size refuse to start unless `Http:Concurrency:AllowAbovePool=true`;
   - a startup route enumeration refuses an uncapped route outside a reviewed list, or `Prefixes` may only add to the defaults;
   - CIDR guard: refuse 2001::/32, 2002::/16, 64:ff9b::/96, 64:ff9b:1::/48 and public ranges broader than /16 (IPv4) or /48 (IPv6) outside private, CGNAT, loopback, link-local and ULA space;
   - `ConfigureEndpointDefaults` refuses any non-IP endpoint, including code-configured `ListenUnixSocket`;
   - a Production startup warning when `TrustedProxies` is empty;
   - a `//api/x` Kestrel test.

   At the merge:
   - The IPv6-loopback precondition gets an explicit `PORTICO_ALLOW_NO_IPV6=1` opt-out, which turns it into a ledgered skip. The README names the CI image and confirms it has `::1`.
   - The "opens no database connection" check clears the pools first (`NpgsqlConnection.ClearAllPools()`) or counts through a data-source wrapper.
   - `run-evidence.sh` gets `set -o pipefail`, so a failed build stops the run.
   - The route-table test runs once on the merged tree. Any W2 route it flags is a decision, not a failure to silence.
4. **Flow 1, the integrated W2 line** (w2.4-scanner 25644d8, round 5 APPROVED by database, security and QA). QA residuals, done at this merge:
   - re-run W2's e2e and e2e mutants through main's `bin/serve-app.sh` and `bin/count-probe.sh` (or `bin/ci-local.sh`), recording their sha256;
   - relabel the ZIP entry-count survivor `EQUIVALENT (unreachable under the walk's invariants)`, and optionally add a walk-versus-ZipArchive count test;
   - `mutate.py` counts KILLED only with a named failing test.

   W2's gap-22 slice (reading the form before opening the connection) lands on this line before the merge if ready.

   Database's merge mechanics:
   - 990: keep W2's static `roles := array[...]`, and delete line 87 (`array_append`); `grep -c array_append` gives 0. `990_before_011.sql` stays W1's 212465d file, sha-pinned. If W1.1b lands at another commit, refresh the copy and the constant together.
   - `grants_990_scanner_check.sh`: take W2's rewrite, and W2's wording in setup.sh and CI.
   - `TenantPageModel.cs`: **corrected 27 Nov (W8 code F6).** Do NOT take W2's whole file: it calls `SessionContextMiddleware.TenantSlug`, which W1.1c removed. Keep W1.1c's `PublicUrls.TenantSlug`, take ONLY W2's `DeleteTrackedAsync` hunk, and add a test that the page and API tenant resolvers agree on an odd Host.
   - `git rm tests/.../OrderedTestFramework.cs`. `final.sh` uses `PORTICO_TEST_CLASS_ORDER`. Re-run the three-order dotnet evidence on the merged tree.
   - SUITES, CI and `bin/status.sh`: 11 suites (sessions_010 189, control_coverage 187, submit_v2_011 **187** (corrected from 167 by the W8 audit; the branch at 25644d8 and 64ce45d says 187), export_job 35), identical in all three places. Run `bin/check-registration.sh`.
   - The CI env block is main's (W6's). `bin/serve-app.sh` takes W2's scanner patch (via W6's `w6/serve-roles`).
   - **One merge train (W2.4-21c-round1 item 6).** From 64ce45d the web process refuses `ConnectionStrings__Scanner`. So this step lands together with:
     - serve-app.sh writing `$WORK/scanner.connection` (W2's patch, on top of serve-guard);
     - a CI app-job step that starts `--role scanner`.
     The CI app job must be green on the merged result, and W2's e2e re-runs at the post-guard script on a marked cluster.
   - `PorticoFixture.cs` keeps both: main's `Limits:StaffRequestsPerMinute`, and W2's Auth and Scanner strings with `max_connections=400`.
   - csproj keeps W2's `InternalsVisibleTo`.
   - PILOT-READINESS: main's rows, plus W2's rows 19 and 20 renumbered after main's.
   - `tests/expected-probe-unverified.txt` empties.
   - Remove the `api:idempotency-conflict` probe, its F8 use, its ledger entry and its harness spec, then re-measure m11 so the F8 assertions kill it. W6 runs `run-mutants.sh` at the merged head for pristine and m1-m13.
   - **There are two staff document-download routes (W6, 27 Nov).**
     - W4.2's, on main: the staff-queue route, which refuses with 409 `document_not_clean`.
     - W2's: `/api/staff/documents/{id}/download`, which refuses with 403 `document_not_released`.
     - Ruling: ONE route and ONE refusal survives. Main's W4.2 route and console links win. W2's scan gate, worker wake and audit move behind it, and the refusal code is the one main's openapi and console already use.
     - W2's endpoint is deleted, not kept as an alias. F1's assertion (w6/serve-roles 4f9c855) moves to the surviving route.
     - The authz matrix and openapi carry one entry.
     - **The bytes seam (W8 code F1, 27 Nov).** Main's route answers 503 `downloads_unavailable` unless an `IStaffDocumentSource` is registered, and no branch implements one. Without it, every clean file is 503 after this step.
       - W2 builds the production `IStaffDocumentSource` over `IAttachmentStore.OpenRead`, with the tenant from the session, per the DB-issued key contract.
       - W2's pre-serve SHA-256 recheck ("a file changed after its scan is never served") MOVES into that source; it is not dropped.
       - Test: no fake registered, a clean file downloads with 200, and a file altered after its scan is refused.
     - **One audit vocabulary (W8 code F4).** Every action on this entity is `submission_document.*`: `downloaded`, `download_refused`, `scan_status_set`, `scan_failed`, `scan_status_rejected`. Rename W2's `document.*` names, including in 011. Add a closed-list test like `AuthAuditClosedListTests`. A refused pending, infected or skipped download writes a row.
   - Run main's F1, F6 and a11y-sweep served. Flow 1 passes only then.
   - Merged-tree forwarded-headers tests: an untrusted peer's XFF is ignored; a trusted peer's changes both `ip_hash` and the W1.1e key; both keys agree on IPv4, IPv6 /64, mapped and null.
   - W1.1e's order test re-run with W2's startup filter.
   - `appsettings.json` (not only test config) carries `Http:BodyLimits:/api/public/submissions=262144`. Otherwise the body guard's 64 KB default undercuts the endpoint's 256 KB (W8 code note).
5. **Flow 2** (w3.2 = W3.1 on w1.1c), after its review. Flow 2 runs end to end served.
6. **Flow 5**: W5.1 (w5.1 895b78e; api, security and database APPROVE).
   - Condition: a **full setup.sh run on the rebased merge head**, not on 895b78e.
   - The worker half must re-check the cap in its claim and complete path. Once a worker exists, the cap-1 residual window lets the loser of a concurrent request pass after the winner's job finishes (database closure, finding 9).
   - Optional: raise the O1 hold in the race check to about 5 s.

   Rebase onto step 4, per `W5.1-round3.md`'s merge plan:
   - 990 portico_app 12, auth 14, scanner 6;
   - S1a 33, S4c 34, S5c 18 plus the definer column pin on export_job;
   - E2 12;
   - rollback `012_down 990_down 011_down 010_down`;
   - `rollback_011_check` step 2 `012_down, 990_down, 011_down, 990_before_011`, and step 5 `011, 012, 990`;
   - `990_before_012.sql` generated from the merged 990 minus the export pins (don't touch the 011 sha pin);
   - SUITES export_job **122** (corrected from 115 by the W8 audit: 115 was 47d9510, and the branch at 895b78e says 122). The other counts in this step are re-derived by the database closure review that is running.

   - **One same-origin rule (W8 code F5).** `w5.1`'s `SameOrigin.cs` is deleted only AFTER main's `SameOriginWrites` refuses `Sec-Purpose: prefetch` on reads (W1 slice W1.2, on main). Its prefetch test (`StaffExportsTests.cs:586`) carries over. The refusal is 403 `cross_site_request`, and w5.1's openapi `forbidden` changes to it.
   - **Prefetch is refused on READS only (supervisor decision, W1.2 review, 27 Nov).** Browsers never prefetch a POST, and a page script cannot set a `Sec-` header. At this step, drop the POST half of w5.1's `A_prefetch_is_refused_on_the_counted_routes_and_counts_nothing` (StaffExportsTests.cs:586-600) and keep the download half. W1.2's logout test (a write with the header is not refused) stands.
   - Under main's group filter, a cross-site or prefetch export request is refused BEFORE `AuditRoleDenied`, so it writes no `export.*_refused` row. This is accepted as intended: no actor-attributable refusal happened.
   - An empty-body POST to `/api/staff/exports` gets 415 under main's JSON content-type rule. Document `{}` as the default body in openapi, and keep w5.1's matrix rows (scope `full` only).

   Then the W5 worker half: **W5.2**, dispatched 27 Nov on `w5.2` (w5.1 plus w2.4-scanner). Its `MERGE-RESOLUTIONS.md` is compared against this plan at integration.
7. **gate-grants** (w6/gate-grants c3bd4f2): **moved to right after step 1** (see the top). It is re-baselined once 990 lands, and the 11 EXECUTE-to-PUBLIC survivors must die.

**Step 1 evidence trap (W8 audit finding 7).** Step 1 deletes `ReversibleTestFramework.cs`, the only reader of `PORTICO_TEST_ORDER=reverse`. After that, a "reversed" run is a normal run with a wrong label.
- At step 1, main's `ClassOrder` throws when `PORTICO_TEST_ORDER` is set.
- W1's and W5's scripts switch to `PORTICO_TEST_CLASS_ORDER` plus `PORTICO_TEST_CLASS_ORDER_LOG`.
- Evidence asserts the logged order.

**w1.3-reset (gap 25, staff-assisted password reset; migration 014)** merges after step 6, once its round 2 is approved. In the merge commit, conditions **R1-R4** from W1.3-round1.md:
- R1: w5.3's rollback chains put 014_down first; the 012/013 mechanical diffs drop the reset pin; refresh 990_before_014; counts S1a 47, S5 26, E3 15.
- R2: SameOriginWrites covers both new route groups, tested with a foreign Origin.
- R3: the reset page sends no-referrer and drops the token from the URL; the proxy scrubs `token=` from its logs.
- R4: SessionContext is reconciled with TenantView.
- Then W1.3b builds the four pages on the integrated tree (`artifacts/w1/w1.3/PAGES-TODO.md`).
- The password_reset_014 count is now 56, after W1.3.1.

**w4/totp-replay-on-010 (migration 015, TOTP step through a definer function)** merges after w1.3-reset. It replaces the guard on main (98bd305a). Conditions T1-T3, from W4-totp-replay-2.md:
- T1: every older rollback check (011, 012, 013 and 014) runs 015_down first. Each 990_before_N leaves out the consume pin, and every freshness grep leaves out the pins of all later migrations.
- T2: the pin counts are hand-merged. With 014: [S1a] 26, or 47 on top of w5.3's 46; [S5] 17; [E3] 16. The rollback_010 down chain is 015, 014, 013, 012, 990, 011, 010. Every suite is then re-run.
- T3: the guard on main, which writes the table directly, is replaced by the function version.

**Step 8 (after integration): W3.3, UI deltas against W9's reconciled specs** (on main since 83affa16). W3.2 stays approved as it is. These are deltas to the specs, not defects in approved code.
- **Export page** (`surface-export.md`, as built on w3.2):
  - remove the two single-option selects;
  - change the words: "Full export (ZIP of two CSV files)", "Download export (ZIP)", "N records";
  - key the failure words on the real error codes (not `object_missing` or `timeout`);
  - add a contents card;
  - give a viewer a reason instead of "Ready to download" with no link.
- **Claim pages** (`surface-claim-invite.md`): add a success notice after a claim, and use the new state-4 wording.
- **Invitation message text:** the spec replaces W1.1c's mailer text ("the City", ISO expiry).
- **f6 e2e on w5.2:** it still selects the two labels and expects a single CSV, and must follow decision 8 (one ZIP of businesses, submissions and manifest).
- **Owner:** W3 (or whoever is free) after integration step 6; W9 reviews against the spec.
