# W6 round 1: ci-gate (7416ef4) and flows follow-up (8bdf3e7)

| Reviewer | ci-gate | flows-contract |
| --- | --- | --- |
| devops | APPROVE | — |
| sme-qa | REJECT | APPROVE, with conditions |

One list for both branches. Red first.

## Blockers
1. **Two tenants in the served DB** (qa HIGH; tenant isolation is never merged on trust).
   - `serve-app.sh` seeds a second tenant (`othercity`) with an active form, not only `001_lakeforest.sql`.
   - F1 POSTs once on `othercity.localhost` and asserts the rows carry othercity's `tenant_id`.
   - Rows made on one host are absent when queried for the other.
   - Mutant m7: the tenant resolver ignores the Host header. It must go red.
   - Fix the false "two seeded tenants" workflow comment.
2. **The ledger cannot go silent** (qa HIGH, devops 4).
   - A missing `results.json` fails the step.
   - The ledger pins the PASSED set too, either the passed ids or a count plus ids. A deleted passing test or a drop in passes fails.
   - Show both red.
3. **The survivor ledger** (supervisor ruling): `db/tests/mutation-survivors.json`, exact equality both ways, inert and infra at 0. The gate is then green on main.

## Same round
4. devops 1, 2, 3, 5, 6 (as sent): cancel-in-progress on PRs only; the readiness loop checks the pid; continue-on-error on the waiting step; openssl stderr to the log; build before serve.
5. Commit the full list-reporter output naming the 9 passing tests. Explain or attach the `SessionContextMiddleware` stack trace from `app.log`.
6. Mutant results keep the first `Error:`/`Expected` line of each red test (m1, m4, m5, m6).
7. Correct RUN-NOTES: F4's standing red was the fixture-order defect (fixed in bbc45a9), not W4. Rerun strict after bbc45a9.
8. **Idempotency on `/register/{key}`.**
   - Two direct POSTs with the same key and body give one business, one submission and equal responses.
   - Mutant: the key is regenerated per POST, and the test goes red.
   - `posts.length >= 1` on the double-click is not a proof; keep it only as a UI check.
9. **Antiforgery proof.**
   - The same complete body WITH a valid token gives 2xx or a redirect.
   - Mutant: antiforgery disabled, and the probe goes red.
10. Comments:
    - the authz cells needing accounts are "unproven in CI until W4.2's provisioner lands";
    - fix the "no repository variable to forget" comment on the provisioner stub.
11. A two-case test of `norm_line`: a uuid-only difference confirms the kill, and a digit difference does not.
12. CODEOWNERS for `tests/expected-skips.json` and `db/tests/mutation-survivors.json`.

## After merge
- The supervisor pushes main. The first real CI run is recorded under `artifacts/ci/` (run id, job results, ledger diff).
- If the first run differs from local, re-measure with `skips:write` from the uploaded report and review the diff. Never hand-edit the ledger.
