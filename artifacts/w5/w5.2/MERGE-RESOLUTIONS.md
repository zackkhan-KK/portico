# W5.2 base merge: `w2.4-scanner` (64ce45d) into `w5.1` (94bd965), resolutions

Branch `w5.2`, created from `w5.1`. Merge base of the two lines: 2be8f1d. Sources used: `git show main:docs/reviews/integration-plan.md` (steps 4 and 6),
`docs/reviews/W5.1-round3.md` (merge plan onto 011), the supervisor's two corrections sent to this workstream (TenantPageModel, authz rows), and the header
of `db/migrations/012_export.sql` ("MERGE ONTO 011").

Git reported 11 conflicted files. Every one is below, then the files that merged without a conflict but needed a change to build or pass (semantic
conflicts), then everything the plan does NOT decide that I either had to compute or leave alone.

## A. The 11 textual conflicts

| # | File | Hunks | Resolution | Reason |
| --- | --- | --- | --- | --- |
| 1 | `db/migrations/990_role_grants.sql` | 1 | Took W2's static `roles := array['portico_app','portico_auth','portico_scanner']` and deleted w5.1's `array_append` line. Kept BOTH sides' pins (w5.1's two `export_*` rows for portico_app, W2's scanner rows and W2's changed signatures). Header chain updated to "012_down, 990_down, 011_down, 010_down, 008_down". `grep -c array_append` = 0. | Plan step 4, 990 bullet. |
| 2 | `db/tests/grants_990_scanner_check.sh` | 3 (add/add) | `git checkout --theirs`: W2's whole rewrite. | Plan step 4: "take W2's rewrite, and W2's wording in setup.sh and CI". |
| 3 | `db/tests/definer_008_test.sql` | 2 | S1a is **35** (13 from 008, 11 from 010, 9 from 011, 2 from 012), message and header comment updated. S5c is **18** columns: W2's 15 (including `submission_document.scan_status`) plus w5.1's 3 (`export_job.failure_code, opens, status`), sorted. S4c stays 34 (W2's number; 012 adds no definer policy). | W5.1-round3 "S5c = 18" and S4c 34 confirmed; S1a differs from the plan, see section C. |
| 4 | `db/tests/sessions_010_test.sql` | 2 | E2: portico_app pins are **13** = W2's 11 (with the changed `issue_upload_intent` and `public_submit` signatures, `delete_own_unconsumed_upload_keys`, `record_upload_refusal`) plus the two `export_*` functions. E3 (14) and E3b (scanner, 7) untouched. | W2's literal list plus w5.1's two; see section C for the plan's "12". |
| 5 | `db/tests/rollback_010_check.sh` | 1 | `for down in 012_down 990_down 011_down 010_down`. | W5.1-round3 "rollback order is `012_down 990_down 011_down 010_down`". |
| 6 | `setup.sh` | 4 | SUITES keeps both: submit_v2_011 (187) then export_job (122). grants_990 wording and comment: W2's ("exactly its pinned seven"). The three w5.1 additions (rollback_012, export_012 legacy/concurrency checks) kept after grants_990. | Plan step 4 (W2's wording), step 6 (export suite kept). Counts are measured, see section C. |
| 7 | `.github/workflows/portico-tests.yml` | 3 | SUITES block: both suites in the same order and with the same counts as setup.sh. The grants_990 step: W2's name. All three w5.1 export steps kept (rollback 012, legacy and concurrent requests, deficient-rollback check). | Plan: "identical in all three places" (setup.sh, CI, bin/status.sh). |
| 8 | `bin/status.sh` | 1 | Both `run_suite` lines, same order and counts as setup.sh. | Same. |
| 9 | `.gitignore` | 1 | Union: `outbox/` (w5.1) plus `graphify-out/`, `**/playwright-output/`, `artifacts/w2/w2.4/final/e2e-output/` (W2). | Both are pure additions. |
| 10 | `src/Portico.Api/Infrastructure/Session/SessionContextMiddleware.cs` | 1 | Took w5.1's side: `TenantSlug` and its regex are NOT restored. The middleware keeps `urls.TenantSlug(...)` (PublicUrls). | Supervisor correction, W8 code finding F6: W1.1c removed the helper and a second host-to-tenant rule must not return. |
| 11 | `tests/Portico.Api.Tests/Infrastructure/PorticoFixture.cs` | 1 | Kept both: w5.1's `SeedBusinessAsync` and W2's `MaxOpenConnections`. Everything else in the file merged cleanly (w5.1's `LakeAdmin`, `OtherAdmin`, mail outbox, `Public:BaseUrlTemplate`; W2's Scanner login, 400 connections). | Both pure additions. |

## B. Files that merged without a textual conflict but were wrong (semantic conflicts)

| File | Change | Reason |
| --- | --- | --- |
| `src/Portico.Api/Web/TenantPageModel.cs` | NOT "take W2's whole file" (plan step 4). The file exists only on W2's line (w5.1 has no pages), so it arrived whole and called the removed `SessionContextMiddleware.TenantSlug`. Kept W2's file with its `DeleteTrackedAsync` hunk and changed ONLY the host rule: `AnonymousSession.EstablishAsync` takes the `PublicUrls` service and calls `urls.TenantSlug(host)`. | Supervisor correction (W8 F6): one host-to-tenant rule for pages and /api. |
| `tests/Portico.Api.Tests/HostToTenantParityTests.cs` (new) | A page and the API get the same odd Host (mixed case, port, trailing dot, foreign domain, two labels, the bare domain) and must agree on whether a tenant was named. 8 cases. | Supervisor's requested test. |
| `tests/Portico.Api.Tests/PublicIntakeRound2SUnitTests.cs` | `S13_a_tenant_slug_with_a_trailing_newline_is_not_a_slug` reflected on the removed `SessionContextMiddleware.TenantSlug`; now builds a `PublicUrls` and calls `TenantSlug`. | The helper it reflected on no longer exists. |
| `src/Portico.Api/Infrastructure/Http/PublicUrls.cs` | `SlugPattern` is `\A...\z` instead of `^...$`. | REAL DEFECT FOUND BY THE MERGE: with `^`/`$`, `PublicUrls.TenantSlug("lakeforest\n.portico.app")` returned `"lakeforest\n"` (W2's S13 test pinned the rule on the old helper; W1.1c's helper lost it). A newline in a Host label is a tenant slug otherwise. |
| `api/openapi.yaml` | Added `GET /api/staff/documents/{id}/download` (staff_viewer) and `POST /api/staff/documents/{id}/scan` (staff_reviewer), commented as interim. | `StaffGateTests` (w5.1) requires every `/api/staff` route to be in the contract; W2's two routes were not. Plan step 4 deletes W2's endpoints in favour of W4.2's route; these two entries go with them. NOT deleted here: W4.2's route is not on this line, and the e2e of W2 drives these routes. |
| `db/tests/submit_v2_011_test.sql` | The two `s011_probe` role blocks now name the role `s011_probe_<md5(current_database())>` (psql `\gset`, `:"probe"`); no assertion added or removed (187 stays 187). | FOUND BY THE GATE'S CONTROL STEP on the merged base (`logs-base/gate-red-c98c269.log`): the probe role is cluster-wide, and the gate runs the suite on 8 clones of one cluster at once, so one clone's `drop role` failed on the privileges another clone had just granted ("3 objects in database ..._c5_submit_v2_011"); control failed on 3 of 8 copies. The file is byte-identical to W2's 64ce45d, so W2's tree has the same flake. |
| `db/rollback/990_before_012.sql` | Regenerated from the MERGED 990 minus the export pin lines (3 header lines, then the merged 990 without them). The plan said so ("regenerated from the merged 990 minus the two export lines"); `rollback_012_check.sh` diffs it mechanically. | The w5.1 copy was the pre-011 990 and would raise (`issue_upload_intent(uuid,text,bigint,text) ... does not exist`). `990_before_011.sql` was not touched (it is W2's/W1's, sha-pinned per plan). |
| `db/tests/rollback_011_check.sh` | Step 2 is `012_down, 990_down, 011_down, 990_before_011`; step 5 re-applies `011, 012, 990`. | W5.1-round3 and the plan, step 6, verbatim. |

## C. Where the plan's numbers do not match the merged tree (measured, not guessed)

The plan and W5.1-round3 give counts computed against W1's 011 (before W2 added `delete_own_unconsumed_upload_keys`, `record_upload_refusal`,
`known_storage_keys` and the changed signatures). They were checked against the real merged database; the merged tree is the authority:

| Item | Plan says | Merged tree (64ce45d + w5.1) | How checked |
| --- | --- | --- | --- |
| 990 portico_app pins | 12 | 13 | count of rows in `990_role_grants.sql` / `role_execute_pin`; sessions_010 E2 passes with 13 |
| 990 portico_scanner pins | 6 | 7 (before 013) | same; `grants_990_scanner_check.sh` asserts 7 |
| definer_008 S1a | 33 | 35 | suite green with 35 and the list above |
| sessions_010 E2 | 12 | 13 | suite green |
| S5c | 18 | 18 | agrees |
| SUITES export_job | 115 | 122 | setup.sh exact count |
| SUITES submit_v2_011 | 167 | 187 | setup.sh exact count |
| Suite total | 11 suites | 11 suites | agrees |

Decision for the supervisor: the plan numbers are stale for W2's 64ce45d; compare against the right-hand column.

## D. Not applicable to this tree (the plan lists them for the merge with `main`, which this branch does not contain)

`TenantPageModel` "W1.1b one-line edit" (EstablishAnonymousAsync is already in W2's file), `git rm ReversibleTestFramework.cs / OrderedTestFramework.cs`
(neither exists here: ClassOrder is main's), the `StaffLogoutEndpoints` ruling, the W1.1e round-2 items, `PorticoFixture` `Limits:StaffRequestsPerMinute`,
PILOT-READINESS rows, `tests/expected-probe-unverified.txt`, the `api:idempotency-conflict` probe removal, CI env block and `bin/serve-app.sh` scanner patch,
and the one-route ruling for staff document downloads (see the openapi row above). None was attempted; the real integration does them.

## D2. After the base merge: what 013 changed in the same files (so the real integration can add its own on top)

The base merge above is commit 81bba6b (green: `logs-base/`). The worker commits then change these merge-touched files again; the numbers the real integration must reach
once 013 is in: 990 portico_app 13, portico_auth 14, **portico_scanner 14** (011's 7 + 013's 7); definer_008 S1a **42**, S4c **36** (two new `export_job` definer policies:
`definer_select`, `definer_update`), S5c **23** (five new `export_job` update columns: attempts, completed_at, lease_until, row_count, storage_key); sessions_010 E3b 14;
SUITES gains `export_worker_013|export_worker_013_test.sql|97` in setup.sh, CI and bin/status.sh; rollback order `013_down, 012_down, 990_down, 011_down, 010_down`;
`rollback_011_check` and `rollback_010_check` run `013_down` first and re-apply 013 before 990; `990_before_012.sql` is the merged 990 minus EVERY export pin line (012's two and
013's seven) and `990_before_013.sql` minus the seven worker lines. 012's `export_request` also counts the cap again after its insert (the residual window of 7b). One decision
changed the file shape after the first plan: supervisor decisions 8-11 (27 Nov) made the export ONE ZIP (`exports/<tenant>/<job>.zip`: businesses.csv, submissions.csv, manifest.csv),
so `IExportStore`'s read regex, the download's content type and W5.1's store tests moved from `.csv` to `.zip`, and the f6 e2e unzips.

## D3. After round 1 (docs/reviews/W5.2-round1.md): numbers that moved for the real integration

SUITES `export_worker_013` is now **103** (setup.sh, CI, bin/status.sh). 012 grants the definer SELECT on `failure_code` (the cap counts only jobs the worker did not fail); 013 grants only
`attempts` on top. 013 adds the indexes `business_tenant_id_idx` and `submission_tenant_id_idx`, the check `export_job_storage_key_check`, and its two policies now carry
`app_actor_type() = 'none'`; S4c stays 36, S5c 23, S1a 42, scanner pins 14. The gate runs 121 mutants, the same 6 owner-cut survivors.

## E. Kept as instructed

`tests/authz/matrix.ts`: w5.1's rows for `POST /api/staff/exports` (scope `full` only) kept as they merged. `SameOrigin.cs`: w5.1's kept, not deleted.
