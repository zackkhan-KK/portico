# W8 cycle 1 triage (27 Nov, main 61dacf9)

Ruling 13.7: every finding is either dispatched or deferred, in writing. The audit lead's claims audit is still running; its findings are appended here when it reports.

## inspector-ux

| # | Finding | Decision | Owner |
| --- | --- | --- | --- |
| 1 | F5: no branch builds the export worker; an export never completes | **Accepted.** A dispatch failure, owned by the supervisor. | W5.2 (new workstream, dispatched) |
| 2 | F2: "Invitation sent" when the mailer only writes a file to the outbox | **Accepted.** The page must say what is true now. A real mailer is a pilot item (PILOT-READINESS gap 12). | W4, W3.2 item 28 |
| 3 | F3 to F2: "More information needed" is a dead end for the applicant | **Accepted, deferred one cycle.** It needs W2.5's tenant contact setting. | W4.3 (after W3.2) |
| 4 | Seeded tenant colour (green) overrides cobalt (§4) | **Owner decision** (owner item 9) | Owner |
| 5 | F4: "Certified — letter issued" when no letter exists | **Accepted.** Relabel to "Certified" until the letter scope is decided (owner item 6). | W2.5 (seed) |
| 6 | F1: help text promises a confirmation email; the received page says nothing about what happens next | **Accepted** | W2.5 (dispatched) |
| 7 | F3: staff command bar has no search and no signed-in name | **Accepted** for the signed-in name. Search is **deferred** to NOTES (not needed by any flow). | W4.3 |
| 8 | F5: two single-option selects on the export page; the file contents are not described | **Accepted** | W4.3 |
| 9 | F2: business sign-in errors are weaker than staff's; no route for a forgotten password | **Accepted** | W4.3 |
| 10 | Three error-summary patterns; "Submitted" and "Sent" for the same date | One-word fix **accepted**. Unifying the pattern is **deferred** to NOTES (post-demo). | W4.3 |

## inspector-code

| # | Finding | Decision | Owner |
| --- | --- | --- | --- |
| F1 | No `IStaffDocumentSource` anywhere: after step 4, every clean file is 503 | **Accepted, flow-blocking.** Integration plan step 4 updated. | W2.6 (before W2.5) |
| F2 | The same-origin check compares Origin to `request.Scheme`; behind a TLS proxy every browser write is 403 | **Accepted.** Pilot-blocking, not demo-blocking (the demo serves TLS from Kestrel). PILOT-READINESS gap 24. | W1.1e.2 (XForwardedProto from trusted proxies, plus the test); W6 deploy-1 (proof through a plain-HTTP proxy) |
| F3 | `/account` pages hold two pool slots during Argon2 and are not concurrency-capped | **Accepted.** `CommitAndReleaseAsync` at the 3 call sites. Ruling: `/account` and `/staff` are capped. | W4, W3.2 item 29; W1.1e.2 (prefixes) |
| F4 | Three audit vocabularies for document actions; W2's refused downloads are unaudited | **Accepted.** Ruling: `submission_document.*`, with a closed-list test. Integration plan step 4. | W2.6 |
| F5 | w5.1's duplicate same-origin rule; the merge would drop the prefetch refusal | **Accepted.** Integration plan step 6. | W1.2 (main: prefetch refusal in `SameOriginWrites`) |
| F6 | Plan step 4 "take W2's whole TenantPageModel" undoes W1.1c | **Accepted.** Plan corrected. W5.2 told before it reached that file. | Supervisor; W5.2 |
| F7 | No per-account limit on business writes, each of which writes an audit row | **Accepted** | W4, W3.2 item 30 |

NOTES.md candidates from both inspectors are filed in `docs/NOTES.md` under 27 Nov. The export-scope narrowing (openapi still promises businesses, submissions and documents in csv, json and zip under a "contractual Data Portability Commitment", but w5.1 builds full CSV only) is raised to the owner as item 10.
