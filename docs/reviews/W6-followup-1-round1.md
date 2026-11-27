# W6 followup-1 round 1 (27 Nov, head 5b8db6a on main 5ed51ba)

| Check | Result |
| --- | --- |
| sme-qa | REJECT, narrow (2 blockers) |
| Supervisor reproduction | setup twice; 9 suites exact; migrate-twice 9/9; gate 73/79 (0 inert, 0 infra); dotnet 450/450; harness 154/214/0 |
| Supervisor ledger-red | ledger-red 8/8 PASS when given an out dir |
| Supervisor served app | **1 FAILED** (F8 test, below); skips:check exit 0 |

Proven: F6 (`bin/ready-status.sh`, wired, 11/29 red on the old rule, 29/29 green); F5's eight cases; m10 killed for the right reason; the F8 test logic.

One pass. Red first. Every record's first line is `git rev-parse HEAD`. Record the sha256 of the spec and runner files the run used.

## Blockers
1. **The count-probe step runs in the wrong directory** (qa 1).
   - `defaults.run.working-directory: tests` means `bin/count-probe.sh` gives exit 127, and every app job fails, and so does `gate`.
   - Fix: add `working-directory: .`.
   - Add a harness spec that fails when an app-job step runs `bin/…` without `working-directory: .`.
2. **The F8 test fails on main** (qa 2, supervisor reproduction: `Expected: 409, Received: 201`). 011 is not on main.
   - Gate it on a surface probe, as the attachment tests do: a 409 on a different-body replay means the surface is present.
   - Add a ledger entry waiting on API 011 (W2).
   - The served run on main gives 0 failed, and skips:check is green.
3. **`mutation-ledger-red.sh` exits 0 without measuring anything** (supervisor).
   - `OUT=$(mkdir -p "${1:?out dir}" …)` only fails the subshell. The script then writes `/ledger-red.txt` and exits 0.
   - Fix: check `$1` before the substitution, and exit non-zero when no case ran.
   - Add a test: no argument gives a non-zero exit.

## Same pass
4. **Case (g)** proves INERT alone (qa 3). The doctored ledger includes `rls-table proof_inert`. Assert that "NEW SURVIVOR" is absent.
5. **ledger-red in CI** (qa 4): run it in a `workflow_dispatch` plus nightly job, list it as a manual proof in the registration guard, and state in the workflow that it is not in the required gate.
6. **Mutant records explain themselves** (qa 5).
   - Trigger on any red block, not on matcher names.
   - Keep `Expected:`, `Received:` and the first `+`/`-` diff lines.
   - Re-measure m6 and m10.
7. **The count probe reads the app, not the serve script's own echo** (qa 6).
   - The app logs its effective `Attachments:RootPath` and `Intake:BodyDeadlineSeconds` at startup, and the probe reads those.
   - Check 3 fails when `PORTICO_BODY_DEADLINE_SECONDS` is unset in CI.
   - Until W2.2 lands, the deadline line is absent on main, so ledger that check, don't pass it.
8. **Probe spec coverage** (qa 7):
   - a stub `psql` on PATH for check 4, with one red case (ERROR) and one green;
   - a case where the root is a regular file.
9. **Cross-tenant JSON route** (qa 8):
   - a POST to `/api/public/submissions` with the othercity host gives `{1,1}` for othercity and `{0,0}` for lakeforest;
   - plus a JSON-route mutant.
10. **Evidence** (qa 9, 10, 11):
    - re-measure pristine and m10 on the rebased tree;
    - mark m1-m5 and m7-m9 as legacy in RUN-NOTES, or re-run them;
    - "Ten" → "Eleven";
    - add m12 for the 200 pin (the page redirects, or answers 201).

Then report item → sha → red → green. Deployment (`w6/deploy-1`) runs in parallel. Do these first if they're quicker; they block nothing else.
