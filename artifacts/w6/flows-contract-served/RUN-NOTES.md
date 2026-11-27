# W6 flows-contract: F1, F4 (public half) and F6 proven against a SERVED app

App under test: `w2.2-attachments` at d6d916b (`git archive`, nothing merged into this branch), Kestrel over HTTPS with a
self-signed certificate, Postgres 16 in a throwaway container, migrations 001 to 009 and `db/seed/001_lakeforest.sql`.
Served with `artifacts/w6/serve-app.sh`. Tenant host `https://lakeforest.localhost:7443`.

```
PORTICO_BASE_URL=https://lakeforest.localhost:7443 PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_STRICT_SURFACES=1 \
DATABASE_URL=postgresql://postgres:x@127.0.0.1:<port>/<served db> \
npx playwright test e2e/flows/f1-public-registration.spec.ts e2e/flows/f4-second-form-type.spec.ts \
  e2e/flows/f6-screen-reader.spec.ts e2e/public-form-errors.spec.ts --project=e2e
```

## Green (strict, HTTPS): `playwright-strict-green.json`

28 passed, 1 failed, 0 skipped. The one failure is F4's third test (a reviewer accepts and a registration letter is
issued): it needs the staff console (W4), which is not built, and strict mode makes a missing surface a failure.

| spec | tests | result |
|---|---|---|
| F1 `f1-public-registration.spec.ts` | 7 | 7 passed (no attachments; two attachments with ONE POST; two document rows stored `pending`; `.exe` refused; renamed `.exe` refused; double submit; unknown field) |
| F4 `f4-second-form-type.spec.ts` | 3 | 2 passed, 1 failed (W4) |
| F6 `f6-screen-reader.spec.ts` | 11 | 11 passed (2 forms x 4 tests, plus 3 live-region tests) |
| `public-form-errors.spec.ts` (W2.2's) | 8 | 8 passed |

`playwright-strict-authz-register.json`: the matrix row `POST /register/{key}`, anonymous, 400 (1 passed). The other seven
roles of that row need `PORTICO_TEST_ACCOUNTS`, which nothing provisions yet (staff and business sign-in are W1 and W3).

## Red: the new assertions fail when the page is broken (`red-against-mutant-app.txt`, `app-mutants.patch`)

The same specs against a copy of the app with three defects (served on port 7444):

| mutation | tests that go red |
|---|---|
| `FileSniffer.Sniff` returns PDF for every file | F1 `.exe` refused, F1 renamed `.exe` refused |
| the error summary is `role="alert"` instead of `role="group"` | F6 failed-submit test, both forms |
| `aria-live="polite"` removed from the file control's region | F6 "2 files chosen." |

5 failed, 13 passed on that run (F1 and F6 only).

## Limits stated plainly

- Chromium does not expose the bytes of a multipart request that has file parts (neither Playwright's `postDataBuffer`
  nor the DevTools `Network` domain), so "`name="f.documents"` twice in the body" cannot be read off the wire. The spec reads
  the outgoing parts from the form (`FormData`), asserts the wire is ONE `multipart/form-data` POST with zero requests to
  `/api/public/uploads`, and proves the server received both files by the two `submission_document` rows.
- `submission_document.filename` holds the storage key, not the visitor's file name (finding for W2 / migration 011); the
  specs do not assert names in the database.
- The contract change (`POST /register/{key}` replaces `POST /api/public/uploads`) is unverified against the proposal (owner ruling 7).
- Authz matrix: 19 operations x 8 roles = 152 cells before and after (one operation swapped for another).
