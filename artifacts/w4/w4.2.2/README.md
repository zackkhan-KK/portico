# W4.2.2: the flaky focus test

Base: main e58617b. One test, `staff-queue.spec.ts` "a retry that fails again puts focus on the new alert, in the list and in the pane, and Back
from not-found lands on the list", flaked in several served runs (W3.2 `ledger-flaky-206d61c`, W4.2.1's first run). Every log's first line is the
head SHA it ran at; `scripts/repeat-run.sh` generated them.

## Cause

The last step opens a foreign application id (the pane says "Application not found"), then clicks "Back to the applications list" and expects
the first row to be focused. The list and the pane load side by side. `showIdle({ focus: true })` moves focus to the first row only if the rows are
already drawn; if the click lands while the list request is still in flight there is no row, and focus goes to the status filter (right for an
empty list). The test clicked without waiting for the list, so it raced the list request. The product behaviour is fine; the test was wrong.

## Fix

The test waits for the list to be drawn (the first `a.row-link` visible) before it clicks Back. It waits on the rendered state, which exists only
after the request is answered; no timer.

## Proof (each on its own `docker run --rm` Postgres 16, served by `bin/serve-app.sh`, `CI=true`, `--retries=0`, `--repeat-each=20`)

| run | log | result |
| --- | --- | --- |
| before the fix | `before/run.log` | **1 failed, 19 passed**: `toBeFocused` on the first row, "Received: inactive" |
| after the fix | `after/run.log` | **20 passed** |

`after/serve.log` says one uncommitted non-artifact change: the spec edit, committed with this README (`before/serve.log` says none).
