# W6 flows-contract: F1, F4 (public half) and F6 proven against a SERVED app

App under test: `w2.2-attachments` at d6d916b (`git archive`, nothing merged into this branch), Kestrel over HTTPS with a
self-signed certificate, Postgres 16 in a throwaway container, migrations 001 to 009 and `db/seed/001_lakeforest.sql`.
Served with `artifacts/w6/serve-app.sh`. Tenant host `https://lakeforest.localhost:<port>`.

```
PORTICO_BASE_URL=https://lakeforest.localhost:7443 PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_STRICT_SURFACES=1 \
DATABASE_URL=postgresql://postgres:x@127.0.0.1:<port>/<served db> \
npx playwright test e2e/flows/f1-public-registration.spec.ts e2e/flows/f4-second-form-type.spec.ts \
  e2e/flows/f6-screen-reader.spec.ts e2e/public-form-errors.spec.ts --project=e2e
```

## Green (strict, HTTPS): `playwright-strict-green.json`

29 passed, 1 failed, 0 skipped. The one failure is F4's third test (a reviewer accepts and a registration letter is
issued): it needs the staff console (W4), which is not built, and strict mode makes a missing surface a failure. The CI
ledger lists that test explicitly as waiting on W4.

| spec | tests | result |
|---|---|---|
| F1 `f1-public-registration.spec.ts` | 8 | 8 passed (no attachments; two attachments, ONE POST; two documents stored in the right tenant, linked, reference equal, sizes equal; double click gives one registration; `.exe` refused; renamed `.exe` refused; double submit; unknown field) |
| F4 `f4-second-form-type.spec.ts` | 3 | 2 passed, 1 failed (W4) |
| F6 `f6-screen-reader.spec.ts` | 11 | 11 passed |
| `public-form-errors.spec.ts` (W2.2's) | 8 | 8 passed |

`playwright-strict-authz-register.json`: the matrix row `POST /register/{key}`: anonymous with a bare POST, and anonymous with a
COMPLETE valid body but no token, both 400 (2 passed). The seven signed-in cells are annotated `unproven`: they need
`PORTICO_TEST_ACCOUNTS`, which nothing provisions yet (staff and business sign-in are W1, W3, W4).

## Red: the assertions fail when the page is broken

Two sets, each against a copy of the app with one defect applied at a time. Every run also shows the one standing red (F4's
staff-accept test, W4), so "N red" below means N minus one new reds.

First round (`red-against-mutant-app.txt`, `app-mutants.patch`, three defects at once on port 7444): sniffer accepts everything,
summary is `role="alert"`, `aria-live` removed.

Second round (`mutants/*.patch`, `run-mutants.sh`, one defect per app, output in `results/<mutant>.txt`):

| mutant | tests that go red (besides the W4 one) |
|---|---|
| m1 extension kept, magic-byte sniff replaced by the file extension | ONLY the renamed-exe test |
| m2 the "Fix the problems" status text changed | F6 empty file, F6 oversized file |
| m3 one summary link dropped | F6 failed-submit (both forms), and both refusal tests (their link assertion) |
| m4 fields reordered in the page | F6 Tab order (both forms) |
| m5 the registration written before the refusal | both refusal tests (their 0-rows assertion) |
| m6 only the first file stored | the stored-documents test (count and sorted sizes) |

## Limits stated plainly

- Chromium does not expose the bytes of a multipart request that has file parts (neither Playwright's `postDataBuffer`
  nor the DevTools `Network` domain), so "`name="f.documents"` twice in the body" cannot be read off the wire. The spec reads
  the outgoing parts from the form (`FormData`), asserts the wire is ONE `multipart/form-data` POST with zero requests to
  `/api/public/uploads`, and proves the server received both files by the two `submission_document` rows. Accepted by the supervisor.
- `submission_document.filename` holds the storage key, not the visitor's file name; migration 011, item 3 (W2) is where that goes.
- The contract change (`POST /register/{key}` replaces `POST /api/public/uploads`) is unverified against the proposal (owner ruling 7).
- Authz matrix: 19 operations x 8 roles = 152 cells before and after, plus one extra anonymous probe.
