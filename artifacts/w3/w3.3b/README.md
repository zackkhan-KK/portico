# W3.3b evidence (closure list `docs/reviews/closure-28nov.md`, items 1-4)

Branch `w3.3a`, new commits on top of `e86781ee`. Code head: **19261706**. Every later commit before this README changes only
`artifacts/`, `tests/expected-skips.json` (`e254b592`) or `docs/coordination/`. Each log's first line is `git rev-parse HEAD` of the checkout
it ran in.

## The items

| # | Item | Where | Status |
|---|------|-------|--------|
| 1 | An expired export reads Expired for every role, with no link, no count and no "Ready" | `staff-exports.js` render(); test `staff-exports-script.spec.ts` "an export past its hour reads Expired for every role…" (admin and non-admin) | proven: red, then green, then a mutant caught |
| 2 | Server-rendered **What you will get** card, visible with JavaScript off (E2, E9, 9b-3) | `Pages/Staff/Exports.cshtml`; test `StaffBusinessExportPagesTests` "Every_role_sees_the_What_you_will_get_card…" (admin, reviewer, viewer) | proven: red, then green, then a mutant caught |
| 3 | `f5-full-export.spec.ts` unzips the download, checks `businesses.csv`, `submissions.csv` and `manifest.csv`, each file's BOM, and that the manifest counts match the database; "as CSV" is dropped from the name | `tests/e2e/flows/f5-full-export.spec.ts`, `tests/lib/zip.ts` (byte-identical to w5.3's, blob `fde7db77`) | **written, not proven** until integration |
| 4 | The brittle script-source literal assertions in `StaffBusinessExportPagesTests` are replaced | the lede test renamed; the literals are gone, and item 2's test covers the card | green |
| 5 | ZIP of two vs three files | handed to W9 | `docs/coordination/w3-to-w9-export-e2b-deferred.md` section 3 |

**Item 3 is written, not proven.** It needs the export backend, which exists only on `w5.3`. By the supervisor's decision (a) (28 Nov), the
spec stays skipped on `w3.3a`, and its first green run comes when the supervisor integrates `w3.3a` with `w5.3` (integration plan step 8).
The spec is complete and runnable as it stands. It has no mocks, and its only skip is the ledger line (renamed in `e254b592`).

**Expired wording.** This follows `surface-export.md` section 4 row 12, which gives the administrator its own sentence:
- administrator: "Expired. Request a new one."
- reviewer or viewer: "Expired. An administrator can request a new one."

The closure list gives one sentence for everyone, so W9 is asked to confirm row 12 (coordination note, section 2).

**Deferred: E2b** (the `<details>` list of column names, which must be rendered from the `ExportCsv` constants). Those constants exist only on
`w5.3`, and retyping them is forbidden. W3 builds E2b after integration. The note is `docs/coordination/w3-to-w9-export-e2b-deferred.md`.

## Red, then green

| Run | HEAD | Result | Log |
|-----|------|--------|-----|
| dotnet, export pages | fe1ad284 (tests only) | 16 of 17; the card test fails | `red-dotnet.log` |
| served ledger | fe1ad284 | 324 passed, 1 failed (the expired test: the admin row reads "Ready to download"), 17 skipped | `red-served/` |
| dotnet, export pages | 19261706 | 17 of 17 | `green-dotnet.log` |
| served ledger | 19261706 | 325 passed, 17 skipped, 0 failed, no retries; ledger diff = the F5 rename plus one pin | `green-served/` |

## Mutants (`mutants/`, run by `run-mutant.sh` on a `git archive HEAD` export; this checkout is not touched)

| Mutant | Change | Caught by | Result | Log |
|--------|--------|-----------|--------|-----|
| `card-hidden` | adds `hidden` to the card `<section>` | item 2's dotnet test | **CAUGHT** (16 of 17; only the card test fails) | `mutant-card-hidden.log` |
| `expired-reads-ready` | `var gone = false;` (an expired row is treated as live) | item 1's served test | run 1 **INVALID**: 54 unrelated failures from Npgsql read timeouts at about 320 load, so not evidence. It is kept as `mutant-expired-reads-ready.INVALID-run1.log` | |
| | | | run 2 **CAUGHT**: 324 passed, 1 failed, 17 skipped. The one failure is the target: expected "Expired. Request a new one.", received "Full export (ZIP of two CSV files) · Ready to download · … · 12 records" | `mutant-expired-reads-ready.log` |

After run 1, `run-mutant.sh` was tightened. A served mutant now counts as CAUGHT only when the target fails and nothing else does. Any other
failure gives NOT EVIDENCE.

## Whole suites (at 8e7e5164; src/, tests/ and db/ match 19261706 plus the ledger pin)

| Suite | Result | Log |
|-------|--------|-----|
| dotnet, whole suite (`tests/Portico.Api.Tests`, Testcontainers) | 979 of 979, exit 0 | `full-dotnet.log` |
| e2e harness project | 118 passed, exit 0 | `harness.log` |

Run 2 of the mutant and both whole suites came from `heavy-queue.sh W4`, under the one-heavy-run lock (`/private/tmp/portico-heavy.lock`).
The queue waited for W4, took the lock at 17:48 on 29 Nov with a 5-minute load of 24, and released it at 17:56 with rc=0.

## Scripts

`run-dotnet.sh`, `run-harness.sh`, `run-mutant.sh` and `heavy-queue.sh` are in this directory. The served runs use W3's committed
`artifacts/w3/w3.2/scripts/ledger-run.sh`, which starts its own `docker --rm` postgres:16.
