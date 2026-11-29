# W3.3b follow-up: expiry is the server's, and a complete export with no expiry time

The supervisor asked for this after the frontend APPROVE of W3.3b (merge input `ef242542`). The page judges expiry by the browser's clock, so
a page left open still shows the link after the hour. The question was whether the download endpoint itself refuses an expired export, and
what the page does with a complete export that has no `expires_at`.

## 1. The download endpoint refuses an expired export on its own (on `w5.3` @ f47551b0; `w3.3a` has no export backend)

The check is in the database and runs on every download:
- `db/migrations/012_export.sql:353-358`, `export_download_open`: selects the job `for update` only when it is complete, has a key under this
  tenant's prefix and has `completed_at <= now()`. Otherwise it raises `export_not_available`.
- `db/migrations/012_export.sql:362-363`: `completed_at < now() - interval '1 hour'` raises `22023 export_expired`.
- `src/Portico.Api/Features/Staff/StaffExportsEndpoints.cs:197`: the download calls `export_download_open`.
- `StaffExportsEndpoints.cs:90`: `export_expired` maps to **410** "This export is no longer available. Request a new one."
- `StaffExportsEndpoints.cs:71-72`: `StatusColumns` computes `expires_at` as `completed_at + 1 hour` from the same column.

The tests that cover it:
- `tests/Portico.Api.Tests/StaffExportsTests.cs:285` `A_download_after_the_one_hour_window_is_410_export_expired`: a job completed 90
  minutes ago gets 410 and `"code":"export_expired"` over HTTP.
- `StaffExportsTests.cs:608` `The_status_expiry_and_the_410_boundary_are_the_same_hour`: a job at 59 minutes downloads (200), one at 61
  minutes is refused (410), and both report `expires_at == completed_at + 1h`, so the page's hour and the server's hour cannot drift.
- `db/tests/export_job_test.sql:364` [D3]: a job completed 65 minutes ago gets `22023 export_expired` (and [D2] at 55 minutes downloads).
- `db/tests/export_012_mutants.sh:26` `window-interval`: changing the window to ten years makes [D3] fail.

On the page, a click on a link that has outlived its hour is said in words. `tests/e2e/staff-exports-script.spec.ts:60`, "a download the
API refuses is said in words on this page and the reader stays on it", sends a 410 `export_expired` and checks that "This export has expired.
Request a new one." is shown, not the JSON, and that the reader stays on the page.

No server fix was needed.

## 2. A complete export with no `expires_at`: fail closed (deliberate, tested)

- **On the server it cannot happen.** `012_export.sql:166-168` `export_job_complete_has_key_check` requires `completed_at` when the status is
  complete. It is validated at `012_export.sql:399` and tested by `db/tests/export_job_test.sql:413` [K3] and `:415` [K3b]. So
  `StatusColumns` always sends `expires_at` for a complete export.
- **On the page**, a complete row with no `expires_at`, a null one or one that cannot be read used to count as *not* expired: an
  administrator got "Ready to download" and a link. Such a row can only come from a broken answer, so the page now treats it as **expired**
  for every role: the row-12 sentence, no link, no "Ready", no "available until" (`src/Portico.Api/Web/Assets/staff-exports.js`, `expired()`).
  The server still refuses past the hour whatever the page shows.

| Run | HEAD | Result | Log |
|-----|------|--------|-----|
| red (the test only, `b2eb8cc4`) | b2eb8cc4 | 10 passed, **1 failed**: the new test; the administrator row read "Ready to download · … · 5 records · Download export (ZIP)" | `red/run.log` |
| green (the fix, `b053230d`) | b053230d | **11 passed**, 0 failed, `--retries=0` | `green/run.log` |

Both runs used `artifacts/w3/w3.2/scripts/e2e-run.sh <checkout> <out> <port> <work> --project=e2e e2e/staff-exports-script.spec.ts`. It
starts its own `docker --rm` postgres:16, and each log's first line is HEAD. That script is committed without the executable bit, so it was
run with `bash`. These runs are one spec file, not the heavy lock's work.

**Not yet pinned in the skip ledger.** The new test title, "a complete export with no expiry time, or one that cannot be read, is treated
as expired: no link and nothing that says it is ready", needs a full served run (`skips:write`), which is heavy-lock work. An unpinned pass
does not fail `skips:check`. It should be pinned at the next full ledger run, for example at integration step 8.
