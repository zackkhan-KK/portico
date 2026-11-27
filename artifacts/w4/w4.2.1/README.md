# W4.2.1 follow-up (coordinator's four points)

Base 7387501 (w4.2.1). Every log's first line is the head SHA it ran at. The spec edit was uncommitted while the ledger run
measured it (serve.log says "uncommitted non-artifact changes: 2": the spec, and `tests/node_modules`, a symlink to the
installed packages of another worktree; it is not added).

## 1. The ledger: exactly +3 pinned passes

`ledger/` is the served ledger-mode run: `bin/serve-app.sh` (own port 7471, own database), `tests/E2eProvision` accounts,
`CI=true`, `playwright test --project=authz --project=e2e`: **179 passed, 119 skipped, 0 failed, 0 flaky** (`run.log`;
`results.json.gz` is the gzipped report).

| log | what it shows |
| --- | --- |
| `ledger/skips-check-before.log` | `skips:check` against the committed ledger: 119 skips equal, 176 pinned, 179 passed, and exactly three differences, all "PASSES BUT IS NOT PINNED": forms Try again focus, declining Back after a Back, the stale CHECK alone |
| `ledger/skips-write.log`, `ledger/ledger-diff.patch` | `skips:write`, and `git diff tests/expected-skips.json`: three added lines, nothing else |
| `ledger/skips-check.log` | `skips:check` after: 119 skips listed and skipped, 179 pinned and 179 passed, exit 0 |

Two earlier attempts at this run are discarded and not committed: the first ran inside the sandbox where Chromium cannot start
(`bootstrap_check_in ... Permission denied`; every browser test failed, and its `skips:write` was reverted); the second ran
without `PORTICO_OUTBOX_PATH`, so one F2 skip reason gained `env:outbox`, and it had one failure and one flaky test
(`f3-staff-review` "asks for more information and the decision is audited" found no needs_info audit row (cause not established; the retry then timed out on an already-decided record), and the
"a retry that fails again puts focus on the new alert" test needed a retry). Both are in tests this commit does not
touch; neither recurred in the committed run. They are named here, not fixed (no scope added).

### The same measurement on a throwaway Postgres (the proof to read)

`ledger/` above ran on a Postgres container shared by my runs, with ad hoc scripts, before the rule that each run gets its own. It
is kept as history. The two runs below use `scripts/ledger-run.sh` (committed here): a `docker run --rm` Postgres 16 on a port Docker
picks, `bin/serve-app.sh` against it, accounts, `CI=true`, skips check, write, check, and the container is stopped at the end.
Nothing is dropped, no role is altered outside that run's own cluster. Both at head 7c812aa.

* `ledger-repin/`: started from the PARENT ledger (7387501): `skips-check-before.log` = 119 skips equal, 176 pinned, 179 passed, exactly
  three "PASSES BUT IS NOT PINNED" (the three new tests); `ledger-diff.patch` = those three lines and nothing else; `skips-check.log`
  after = 119 / 179 and 179 passed, 0 failed, 0 flaky.
* `ledger-rerun/`: started from the committed ledger (7c812aa): check before is clean and the write changes nothing (`ledger-diff.patch`
  is empty), so the committed pins reproduce on a fresh cluster: 179 passed, 119 skipped, 0 failed, 0 flaky.

## 2. Reviewer finding 1

After the last accepted Back in "declining Back stays correct after a Back and a new choice", the test now asserts the pane says
"Select an application from the list to review it." and that no row has `aria-current`.

## 3. Reviewer finding 8

The replay-after-logout test and the sign-out test each sign in on their own (`ownSession` -> `signIn`, a fresh login through the
real endpoints) instead of borrowing the cached `as('staff_viewer')` session. The "last on purpose" comment and ordering
rule are gone; the replay test stays where it is. Each has `test.setTimeout(90_000)` because a second sign-in with the same TOTP
secret waits for the next window. On this tree (signed-cookie staff sessions, no revocation) the replay test still skips with the
ledger's reason; its order-independence matters once W1.1b's server-side sessions are on the app.

## 4. The first e2e-staff-queue.log is the red run

`e2e-staff-queue.log`: 52 passed, 1 failed, 1 skipped. The failure is the new "stale CHECK alone" test timing out at
`page.waitForRequest` (20 s): the test had an ordering hazard in how it waited for the first, unfiltered list request. It is the
red run of that hazard. `e2e-staff-queue-2.log` (53 passed, 1 skipped) is the same spec after the test was fixed. Neither file
was edited; this README is the label.

`mutants/` holds the three mutants as patches beside their logs (each applies to staff.js at 7387501, checked with
`git apply --check`):

| patch | log | the failing assertion |
| --- | --- | --- |
| `js-stale-check-alone-removed.patch` | `.log` | `toEqual`: the late unfiltered answer adds a row status to the filtered list |
| `js-history-distance-by-name-not-trail.patch` | `.log` | `toHaveURL` after declining Back |
| `js-forms-retry-no-focus.patch` | `.log` | `toBeFocused` after Try again |
