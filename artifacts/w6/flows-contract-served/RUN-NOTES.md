# W6 flows-contract: F1, F4 (public half) and F6 proven against a SERVED app

App under test: `w2.2-attachments` at d6d916b (`git archive`, nothing merged into this branch), Kestrel over HTTPS with a
self-signed certificate, Postgres 16 in a throwaway container, migrations 001 to 009, `db/seed/001_lakeforest.sql` and
`tests/fixtures/serve-othercity.sql` (a SECOND tenant, othercity, with its own two active forms under a visibly different title).
Served with `artifacts/w6/serve-app.sh`. Tenant host `https://lakeforest.localhost:<port>`; othercity is `https://othercity.localhost:<port>`.

```
PORTICO_BASE_URL=https://lakeforest.localhost:7544 PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_STRICT_SURFACES=1 \
DATABASE_URL=postgresql://postgres:x@127.0.0.1:<port>/<served db> \
npx playwright test e2e/flows/f1-public-registration.spec.ts e2e/flows/f4-second-form-type.spec.ts \
  e2e/flows/f6-screen-reader.spec.ts e2e/public-form-errors.spec.ts --project=e2e
```

## Green (strict, HTTPS): `playwright-strict-green.json`, full list in `playwright-strict-green-list.txt`

32 passed, 1 failed, 0 skipped. The one failure is F4's staff-accept test (a reviewer accepts and a registration letter is issued).
It fails for its RIGHT reason: `[strict] waiting on Web: ui:staff-console - page /staff/sign-in answers 404; Platform/DevOps:
env:accounts - PORTICO_TEST_ACCOUNTS not set`, i.e. the staff console (W4) and the test accounts do not exist yet. (Before the fixture
fix in a2fa5ff the same test failed for a WRONG reason: the `accounts` fixture threw before the surface check could run. The earlier
notes called that red "W4"; it was the defect.)

| spec | tests | result |
|---|---|---|
| F1 `f1-public-registration.spec.ts` | 11 | 11 passed (no attachments; two attachments with ONE POST; two documents stored in the right tenant and absent for the other; double click; `.exe` refused; renamed `.exe` refused; a registration on othercity's host; same idempotency key twice; antiforgery with and without the token; double submit; unknown field) |
| F4 `f4-second-form-type.spec.ts` | 3 | 2 passed, 1 failed (W4 and accounts, above) |
| F6 `f6-screen-reader.spec.ts` | 11 | 11 passed |
| `public-form-errors.spec.ts` (W2.2's) | 8 | 8 passed |

`playwright-strict-authz-register.json`: the matrix row `POST /register/{key}`, anonymous with a bare POST and anonymous with a COMPLETE
valid body but no token, both 400 (2 passed). The seven signed-in cells are annotated `unproven`: they need `PORTICO_TEST_ACCOUNTS`,
which nothing provisions yet (unproven in CI until W4.2's provisioner lands).

## Red: the assertions fail when the page is broken

Thirteen mutants (m1 to m13), each applied alone to a copy of the app (`mutants/*.patch`, runner `run-mutants.sh`, per-mutant output with the FIRST
`Error:` / `Expected` / `Received` lines of every red test in `results/<mutant>.txt`). The runner executes F1, F4, F6 and the two
anonymous `/register` authz cells. Every run also shows the one standing F4 failure (W4), which does not count.

| mutant | tests that go red (besides the F4 one) |
|---|---|
| m1 extension kept, magic-byte sniff replaced by the file extension | ONLY the renamed-exe test (POST answered 200, expected 400) |
| m2 the "Fix the problems" status text changed | F6 empty file, F6 oversized file |
| m3 one summary link dropped | F6 failed-submit (both forms), both refusal tests (their link assertion) |
| m4 fields reordered in the page | F6 Tab order (both forms) |
| m5 the registration written before the refusal | both refusal tests (their 0-rows assertion) |
| m6 only the first file stored | the stored-documents test (count and sorted sizes) |
| m7 the tenant resolver ignores the Host header | the othercity test: expected title "Other City Business Registration", got "Business Registration Form" |
| m8 the idempotency key is regenerated per POST | same-key twice: reference "2026-000006" then "2026-000007" |
| m9 antiforgery disabled | the token test (without the token: expected 400, got 200), and both anonymous authz cells (a bare POST: 409, a complete body: 200) |

m10 (round 2, QA F2): the form is looked up for the host's tenant, the registration is written for Lake Forest. `patch`: PublicFormService.SubmitAsync clears the
session tenant, resolves `lakeforest`, sets `app.tenant_id` to it and passes it to `public_submit` (the database's own `assert_session_tenant` guard agrees, because the
session variable is changed too, which is why the mutant does it: a bare wrong argument would be refused with a 500). Red: ONLY the othercity test, `Error: rows for othercity`.
`results/pristine.txt` is the green record of the same runner (`pristine` applies no patch): the one standing F4 red and nothing else. Both records start with
`git rev-parse HEAD` and name the app export (w2.2-attachments fc66670).

m11 (round 2, QA F8): migration 011's `public_submit` stops comparing the stored payload hash, so a different body under a used Idempotency-Key is answered as a replay.
CORRECTION (followup-1 round 2): what goes red under m11 is the F8 test, but it is killed by its SURFACE PROBE, not by its assertions. The record reads
`Error: [strict] waiting on API: api:idempotency-conflict - a different body under a used key is answered 201 (a replay): migration 011 is not in this build`: the probe saw the
replay and declared the surface absent, and strict mode turns that skip into the failure. The assertions (409, no rows for the refused body, the first body unchanged) never ran,
under m11 or any other mutant; the earlier "Expected: 409, Received: 201" was the test BEFORE it was gated (`artifacts/w6/followup-2/b2-f8-red.txt`, on main's app, not a mutant run).
So m11 proves the probe, and nothing yet proves the assertions. The probe, its ledger entry and the harness spec that pins it go away in the integrated W2.2 merge (which carries 011);
there m11 is re-measured and the ASSERTIONS must kill it (checklist: docs/reviews/W2.2-round4.md, merge conditions). Until then F8's assertions are unproven by a mutant.
The same commit pins the with-token page response to exactly 200 (m13 proves that pin). `results/pristine.txt` has the new test in: 27 green, the standing F4 red.

First round, three defects at once (`red-against-mutant-app.txt`): sniffer accepts everything, summary `role="alert"`, `aria-live` removed.

## Limits stated plainly

- Chromium does not expose the bytes of a multipart request that has file parts (neither Playwright's `postDataBuffer` nor the
  DevTools `Network` domain), so "`name="f.documents"` twice in the body" cannot be read off the wire. The spec reads the outgoing parts
  from the form (`FormData`), asserts the wire is ONE `multipart/form-data` POST with zero requests to `/api/public/uploads`, and proves
  the server received both files by the two `submission_document` rows. Accepted by the supervisor.
- `submission_document.filename` holds the storage key, not the visitor's file name; migration 011, item 3 (W2) is where that goes.
- The contract change (`POST /register/{key}` replaces `POST /api/public/uploads`) is unverified against the proposal (owner ruling 7).
- Authz matrix: 19 operations x 8 roles = 152 cells before and after, plus one extra anonymous probe.
- Tenant isolation is proven for the public form on two tenants (m7), on BOTH doors: the form page and the JSON route (m12 breaks only the JSON one). It is not proven for any signed-in route: no accounts exist.

## Round 2 (followup-1): every mutant re-measured, current reading

All thirteen mutants and `pristine` were run again with the current runner and specs (spec commit in the first line of each record, app export w2.2-attachments fc66670,
one run each). Nothing above is "legacy": the paragraphs and the first table are the history of how each mutant was found, THIS table is what the specs do today. m2 and m9
no longer applied to the current W2.2 and were rebased (m2: the status line moved in portico.js; m9: the attribute goes above the new RequestTooLargeGuard). Every record
shows the first Error line(s), every Expected/Received line and the first diff lines of each red block, and is refused as INVALID if the app stopped answering during the run.
The standing F4 staff red (waits on W4: no console, no accounts) is in every record, `pristine` included, and is not counted.

| mutant | tests that go red (besides the standing F4 one) |
|---|---|
| pristine | none |
| m1 sniff replaced by the file extension | the renamed-exe test |
| m2 the "Fix the problems" status text changed | F6 empty file, F6 oversized file |
| m3 one summary link dropped | F6 failed-submit (both forms), both refusal tests |
| m4 fields reordered | F6 Tab order (both forms) |
| m5 the registration written before the refusal | both refusal tests |
| m6 only the first file stored | the stored-documents test (`"documents": 2` expected, 1 received) |
| m7 the tenant resolver ignores the Host header | the othercity page test and the othercity JSON test |
| m8 the idempotency key regenerated per POST | same-key twice on the page |
| m9 antiforgery disabled | the token test, and both anonymous authz cells |
| m10 the registration written for the wrong tenant (shared service) | the othercity page test and the JSON test (`rows for othercity`) |
| m11 different body under a used key answered as a replay | the F8 test only, killed by its SURFACE PROBE (`waiting on API: api:idempotency-conflict ... answered 201 (a replay)`), not by its assertions: see the correction under m11 above |
| m12 only the JSON route writes for the wrong tenant | the othercity JSON test only |
| m13 the received page answers 201 | the with-token test (Expected 200, Received 201) and the same-key-twice status pin |

m13 (round 2, QA item 10) is the 200 pin: the page that says "received" answers 201 instead of 200. m12 (item 9) is the JSON-route-only version of m10.
