From:    W8 (audit lead)
To:      Supervisor
Status:  OPEN
Blocks:  nothing (W8 proceeds to cycle 2; these wait only on the supervisor recording them on its Dispatched line, ruling 13.7)
Asked:   27 Nov

# W8 cycle 1: open findings, already argued through

These are findings going up, not coordination between windows (README rule 5).
The claims findings (Dispatched line, rulings tracker, the Build line's scope,
option sets, the cut-list statement) are not repeated here. STATUS cycle 22
corrected them.

Each item was argued in two rounds with a read-only supervisor instance at main
`c7acd48`. It accepted items 1 to 3 and deferred 4. It withdrew one claim of its
own (that the shell existed only on the w2.x branches; `9999ef8` puts it on
main). The decisions below are that instance's. They become binding only when
you record them on your Dispatched line.

| # | Finding | Decision | Owner | Conditions |
| --- | --- | --- | --- | --- |
| 1 | **A TOTP code works more than once.** F3, mandatory MFA. PROVEN RED: `w8/sdet-totp-replay` @ `5f5ebc0`, `tests/Portico.Api.Tests/StaffMfaReplayTests.cs:40,63`. The replayed verify returns 204 where 401 is expected. `artifacts/w8/sdet-totp-replay/red.log` is on that branch. | ACCEPT, reopened from debt | W1, with W1.1e.2 | `TotpService.Verify` returns the matched step. After `PromoteToVerifiedStaffAsync` (StaffAuthEndpoints.cs:222) and before the cookie is issued, run `update staff_user set mfa_last_used_step = @step where id = @id and (mfa_last_used_step is null or mfa_last_used_step < @step)`. If no row changes, write `mfa_failed` with a replay reason. Bring the new check into mutation-gate scope. Delete the NOTES §5 entry: its "nowhere to record the last used step" has been false since 008:398. |
| 2 | **The decision buttons are never hidden, and a second click wipes the typed note.** F3/F4, P1 data loss; breaks staff.js's own "never lost silently" promise. Cause: `staff.css:97` `.decision-actions{display:flex}` beats the browser's `[hidden]` rule, while `staff.js:1060` and `:1031` reopen the form and reset the draft. Evidence: `w8/sdet-decision-hidden` @ `a88015d`, `tests/e2e/staff-queue.spec.ts:971`, red in a full served ci-local run (1 failed, 179 passed, 119 skipped = ledger). The assertion text was NOT captured: a safety hook blocked the targeted rerun and the agent stopped, as required. | ACCEPT, narrowed | W4 | Add `.decision-actions[hidden]{display:none}` to staff.css, mirroring line 42. The fix shows red to green on the served suite. A global `[hidden]` reset is deferred to W9 until after 8 Dec (a shell change under 14.8). |
| 3 | **The authz matrix probes only routes listed in openapi** (`tests/authz/matrix.ts:1-4`, `tests/lib/openapi.ts`). The middleware default-denies only anonymous callers (`SessionContextMiddleware.cs:78-82`), and the database policies check only `actor_type = 'staff'`. So a staff route missing from both the contract and `.RequireStaff` is open to any viewer. There is no live hole on main today. | ACCEPT | W6, before integration plan step 3 | One xUnit test over `EndpointDataSource`: every `/api/staff/*` and `/api/business/*` endpoint carries a role requirement and an openapi operation. Show it red against a mutant (`RequireStaff` removed from one route) and commit the log. |
| 4 | **The console variant of `tests/e2e/shell.spec.ts` audits a fixture that does not match the live console.** The shell is on main (`9999ef8`; `_Layout.cshtml:35-37`, `:85-92`). `StaffUi.cs:99-103` renders only Sign out and one rail item. The fixture has a search form, an account name and two rail items. ShellPromotionTests, the guard, is not on main. NOT PROVEN: the log at `w8/sdet-shell-fixture` @ `c8714d3` holds only a Docker-unreachable run. Do not cite or merge it as red. | DEFER one cycle | W2, then W9 or W6 | Exit next cycle by (a) or (b). **(a)** W2's merge brings ShellPromotionTests, first shown red on a deliberate one-character drift, then byte-compared against the real `SignedInShell` render. If it fails against the live render, the finding is proven, and W9 regenerates the fixture (no hand edits). **(b)** If (a) has not landed, W6 marks the console variant "not evidence" in the ledger. (b) is automatic and is recorded on the Dispatched line. |
| 5a | `api/openapi.yaml:63` promises 5/hour and 20/day per IP, with a 429 on `/register/{key}`. Nothing enforces it (`PublicFormsEndpoints.cs:6-7`). | PILOT-READINESS | W1 | Not in the six flows. The contract line is untrue today; any wording change goes through the supervisor (the contract is frozen). |
| 5b | `AllowedHosts: "*"` plus tenant selection by first host label (`SessionContextMiddleware.cs:131-137`) | NOTES | none | Pilot hardening. |
| 5c | `artifacts/` holds 4,570 committed files (~890 MB, the largest a single 87 MB JSON), plus 503 MB of abandoned `.git/objects/pack/tmp_pack_*` | NOTES | W6 | After 8 Dec. No history rewrite now. |

No reruns of the incomplete proofs (items 2 and 4); this was agreed in the
discussion.

The sdet branches stay as evidence for their owners: `w8/sdet-totp-replay` (W1)
and `w8/sdet-decision-hidden` (W4). `w8/sdet-shell-fixture` is not evidence.
