# w3/w8-reds: the two unowned W8 reds

Branch `w3/w8-reds` from main `2cbdcce9`; `w8/sdet-decision-hidden` (a88015d7) and `w8/sdet-shell-fixture` (c8714d34) merged `--no-ff`, no conflicts.
Every log here starts with `git rev-parse HEAD` and came from a script in this directory. Postgres: my own `--rm` postgres:16-alpine container on a
random loopback port, marked with `bin/mark-throwaway-cluster.sh`; dotnet uses Testcontainers as the suite always does.

## 1. sdet-decision-hidden: CONFIRMED, FIXED

- Red: `red-1-decision-hidden-served.log` (ci-local, ledger mode): `"Accept" is offered again beside the open decision form`, `Expected: hidden,
  Received: visible`, on both tries. Cause: `staff.css` `.decision-actions { display: flex }` is an author rule, so it beats the browser's
  `[hidden] { display: none }`. `openDecision`'s `actions.hidden = true` had no effect.
- Fix (9dd33181): `.decision-actions[hidden] { display: none; }`, the same pattern as `.filters .toolbar[hidden]`. The test is unchanged.
- Green: `final-served.log`: 182 passed, 119 skipped, ledger exact, no retries. The new pass is pinned in `tests/expected-skips.json` (445bdcf8, one line, from `skips:write`).
  `green-1-decision-hidden-served.log` is the same run before the pin: it shows the ledger refusing an unpinned pass.
- Mutant `mutants/decision-actions-not-hidden.patch`: `mutant-decision-actions-not-hidden.log`. The target test is the only failure (181 passed).

## 2. sdet-shell-fixture: DISPROVED, then WITHDRAWN by W8 and deleted (5832d543)

- Its committed red log was a Docker-unreachable run: no assertion ever executed. The real run is `red-2-shell-fixture-dotnet.log`. All 3 tests fail,
  and only on these differences: the rail is `/register` + `Reports` against `/staff/submissions`; there is no `role="search"` (1 against 0); the command bar has no search and no account.
- Its premise is false on main. "Nothing ties the fixture to the live layout" no longer holds: `SharedShellComponentsTests.The_console_fixture_is_exactly_what_the_layout_renders`
  (ed75540a, W9, after the test's base) byte-compares the fixture with `_Layout`. It passes in the same run. Mutant `mutants/console-chrome-drift.patch` (one
  class on the rail `<nav>`) turns it red, naming the line (`mutant-console-chrome-drift.log`).
- The fixture shows every part of the shell together on purpose (`ConsoleFixtureShell`: search, account and two rail items), so that axe audits all of them.
  For the live page to equal it, the page would need links to `/staff/search` and `/staff/reports`, and neither route exists. The live console's own chrome is axe-audited
  directly by `tests/e2e/staff-queue.spec.ts` (`a11y('queue populated…')`, `detail populated`, `decision form open`).
- The differences are tracked work, not a fixture defect. Staff search is post-v1 debt (`docs/NOTES.md` §7). The account name is W4.3 ux 7
  (`docs/coordination/w9-to-w4-staff-account-name.md`).
- Nothing in the shell or the fixture needs to change. `ConsoleShellFixtureParityTests` was the only red in `full-dotnet.log` (625 of 628).
- W8 withdrew it (the quote is in the message of 5832d543), and 5832d543 deletes it and its Docker-only `red.log`. After that commit the whole suite is 625 of 625 (`full-dotnet-after-withdrawal.log`).

## Suites at the head

| Run | Result | Log |
| --- | --- | --- |
| dotnet, whole suite, before the withdrawal | 625 passed, 3 failed (the 3 disproved parity tests) | `full-dotnet.log` |
| dotnet, whole suite, after 5832d543 | 625 of 625 passed, 0 failed | `full-dotnet-after-withdrawal.log` |
| served CI app job (authz + e2e, ledger) | 182 passed, 119 skipped, 0 failed, skips:check exit 0 | `final-served.log` |
| harness project | 194 passed | `harness.log` |

## Refusal recorded

The safety hook refused one ad-hoc command: `[AntiVibe Safety Guard] DESTRUCTIVE COMMAND BLOCKED (attempt 1/3): pattern "rm -rf"`. It was a scratch-directory
cleanup under `$TMPDIR`. I stopped that action and removed the `rm -rf` from `run-mutant.sh`. Mutant exports are left under `$TMPDIR`.
