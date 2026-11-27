# Main's flows 1 and 6 (and the a11y sweep) against the W2 app, scan worker on, real clamd

Served app: `git archive w2.4-scanner` at b64132f (src, tests and db are those of fd6bcf0). Harness: `git archive main` at f946417 (its `tests/e2e`, `bin/serve-app.sh`,
`bin/count-probe.sh`, `bin/ready-status.sh`, `tests/E2eProvision`), with ONE change to `bin/serve-app.sh`, the patch in `../serve-app-scanner.patch`. Nothing of main was
merged into w2.4-scanner and nothing of w2.4-scanner into main. Postgres 16 and ClamAV (`clamav/clamav-debian:stable`, real signatures: EICAR is FOUND, a PDF is OK) are
containers started for this run and stopped after it.

Command (the script is `../scripts/flows-on-main-harness.sh`; strict mode, so a surface that is missing FAILS instead of skipping):

```
PGHOST=127.0.0.1 PGPORT=55472 PGUSER=postgres PGPASSWORD=... \
  artifacts/w2/w2.4/scripts/flows-on-main-harness.sh <main extract> <w2.4 extract> <out dir>
# serves with main's bin/serve-app.sh (patched), runs bin/count-probe.sh, provisions accounts with tests/E2eProvision, then
# CI=true PORTICO_STRICT_SURFACES=1 npx playwright test --project=e2e e2e/flows/f1-public-registration.spec.ts e2e/flows/f6-screen-reader.spec.ts e2e/a11y-sweep.spec.ts
```

| Spec | Passed | Failed |
|---|---|---|
| F1 public registration (`f1-public-registration.spec.ts`) | 13 | 0 |
| F6 screen reader, both form types (`f6-screen-reader.spec.ts`) | 11 | 0 |
| a11y sweep (`a11y-sweep.spec.ts`) | 6 | 9 (3 tests x 3 pages) |

* The count probe said `ok` with nothing unverified: the app writes `Attachments:RootPath=<dir>` and `Intake:BodyDeadlineSeconds=20` to its own log (this branch's change;
  `tests/expected-probe-unverified.txt` on main lists both and must lose them when this merges).
* The scan worker ran against the real clamd: `Scan pass: 4 examined, 4 clean, 0 infected, 0 not scanned` in the serve log, `clean|4` in `documents-by-scan-status.txt`,
  four `document.scan_status_set` audit rows. F1 asserts the two attachments are `pending` right after the POST; the worker's default loop is 15 s, so that check passed
  (it is a race by construction with a worker running; a faster `Scanner__Worker__IntervalSeconds` would make it flaky).
* The 9 failures are three pages that are not in this app: `/staff/sign-in` (W4's staff console, `ui:staff-console`), `/account/sign-in` (`ui:business-portal`) and
  `/account/claim` (`ui:business-claim`). Each fails in strict mode with "[strict] waiting on Web: ... answers 404". None is a W2 page. The public form rows of the sweep pass.
* The F1 "attachments awaiting scan" row and the F1 other-tenant row both pass here (the other-tenant row needs main's `tests/fixtures/serve-othercity.sql`, which main's
  `bin/serve-app.sh` loads).

Files: `count-probe.log`, `provision.log`, `serve-log-lines.txt`, `documents-by-scan-status.txt`, `run-list.txt` (the Playwright list output).
