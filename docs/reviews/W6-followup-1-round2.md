# W6 followup-1 round 2 (27 Nov, head 537f21d; reproduced at 08fc196, src/tests equal)

| Check | Result |
| --- | --- |
| sme-qa | REJECT, narrow (2 blockers) |
| Supervisor reproduction | **green**: setup twice; 9 suites exact; migrate-twice; gate 73/79 (0 inert); dotnet 450/450; harness 173/215/0; served 41/174/0 with `skips:check` exit 0; ledger-red no-arg exit 64, with an out dir 9/9 PASS |

Verified: items 1, 3, 4, 5, 8 and 9 as claimed; the gate exit codes are unchanged; the `sed -i`-edited b8 log was really re-measured.

## Blockers
1. **m11 is credited to the wrong killer** (qa 1).
   - RUN-NOTES says the F8 assertions kill m11. The record shows the new `api:idempotency-conflict` surface probe kills it, so the 409 / no-rows / unchanged assertions never run under any mutant.
   - Correct the row. Record that the probe and its ledger entry are removed in the integrated W2.2 merge, which carries 011. At that merge, m11 is re-measured so the assertion kills it. Put that in the W2.2 merge checklist (`docs/reviews/W2.2-round4.md` merge conditions).
2. **The probe must fail loudly, never skip silently** (qa 2).
   - Only a connection error, or a 404/405/501 on the form GET, means absent.
   - Any first POST that isn't 201 means present, so the test fails with the real status.
   - A TypeError (a schema shape change) escapes the catch.
   - Harness cases for a 400, 429 and a malformed schema each assert `present:true`.

## Same pass
3. **The workflow guard**: treat `./` as root-relative, derive the prefixes from the repository's top-level entries (`git ls-tree`), and add a `./bin/x` case (qa 3).
4. **Provenance**:
   - the runner writes sha256 lines for the specs, runner and patches into every record;
   - commit the b8 mutant probe (4b424995);
   - the scripts write `<tmp>` themselves, or the README says how it was produced. Never post-process a proof by hand (qa 5, 6).
5. A short-run ledger-red case (a stub gate that swallows stdin) gives exit 1 with "ran N of 9" (qa 8).
6. The `needs` check also parses the block form. State who watches the nightly (qa 9).
7. Before W2.2 merges: run-mutants with `APP_REF` at W2.2's final head, for pristine and m1-m13 (qa 4). This belongs to the W2.2 integrated merge; W6 runs it then.

Then report item → sha → red → green. deploy-1 continues in parallel.
