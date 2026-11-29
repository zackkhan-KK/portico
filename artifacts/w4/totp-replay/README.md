# artifacts/w4/totp-replay: how to read this evidence

The TOTP replay fix (a code is one-time) and its follow-up, totp-replay.1, left evidence in three directories:

| Directory | What it is |
| --- | --- |
| `artifacts/w4/totp-replay/` | The first fix on the main-based branch `w4/totp-replay`: `red.log` (the two W8 tests failing before the fix) and `final/` (mutants, full suite forward and reverse, `setup.sh` twice). |
| `artifacts/w4/totp-replay.1/` | The review follow-up on the same branch: red logs, e2e red and green logs, and `final/`. |
| `artifacts/w4/totp-replay-on-010/` | The same fix as a security-definer function on the 010 schema (branch `w4/totp-replay-on-010`, migration 015): its own reds, `final/`, `final-2.1/`. |

Every log's first line is the commit it was taken at. Every log is written by a committed script under that directory's `scripts/` (`dotnet-run.sh`,
`mutants.sh`, `setup-twice.sh`, `e2e-run.sh`, `sql-suite.sh`, `with-pg.sh`). Nothing here was edited by hand.

## What was regenerated or discarded, and why

Disclosed so that a reader comparing the history with the logs is not surprised.

**`artifacts/w4/totp-replay/`**

- The first attempt at the full-suite forward run was started as a nested background job and died with its launcher, leaving a truncated log. That
  partial file was deleted (it was never committed) and the run was repeated properly. A run that did not finish is not evidence.
- The first set of mutant logs (taken at `2b648431`) was removed in commit `88780823` and regenerated on `88780823`. Reason: after those logs were
  taken, one test was edited (a blocking `.Result` became an `await`), and a log must describe the code it was taken on.
- `final/chain.status` was a note my own shell wrote with `echo`, not the output of a committed script, so it was left out of the evidence commit.
- The dotnet and mutant logs are at `88780823`; the `setup.sh` twice logs are at `1407475c`. The only commit between them changes the setup runner script
  itself. The product and test code are identical across all of them.

**`artifacts/w4/totp-replay-on-010/`** (on branch `w4/totp-replay-on-010`; recorded here so the account is in one place)

- The first "forward and reverse" evidence commit (`7b1dcc1d`) claimed a reverse run that never reversed: that branch switches the order with
  `PORTICO_TEST_ORDER=reverse`, and the run had set the other branch's `PORTICO_TEST_CLASS_ORDER`. It was replaced; the runner now records the framework's
  own "handed to the runner in reverse order" line, which is in the reverse logs and absent from the forward ones.
- An interim full-suite run failed hundreds of tests because Docker Desktop stopped mid-run. It was environmental, never committed, and not counted.
- A deficient-rollback check expected the wrong failure message for one variant and was corrected to the earlier, louder failure it really produces.

**`artifacts/w4/totp-replay.1/`**

- `e2e-run.sh` left its temporary `tests/node_modules` link behind on its first run (the exit trap used a relative path after `cd tests`). Fixed to an
  absolute path in commit `8c18a3c2`; the first e2e red log (`e2e-red-1`) was taken before that fix and is otherwise unaffected.
- A launch of the e2e runner was refused by a safety hook (`rm -rf` on a scratch directory that did not exist yet). It was reported, and the same
  committed script was then run on its own, in a freshly named directory.
