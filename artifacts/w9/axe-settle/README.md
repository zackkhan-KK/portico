# Axe gate: wait for animations (W9, 28 Nov)

Fixes the flake of trial 9fa0678d: `f3-staff-review.spec.ts` "a password alone does not reach the console" failed once at the
"wrong code" gate with color-contrast 2.05:1 (#b4b9c1 on #58877e), a blend sampled while `.button`'s 120 ms colour transition ran
after staff.js re-enabled the button. The fix is in `tests/fixtures/a11y.ts` (`settleAnimations`), not in the product CSS.

Every log's first line is `git rev-parse HEAD`; the runner `tests/scripts/axe-settle-proof.sh` refuses a dirty `tests/` tree.

| Evidence | Commit it ran at | Result |
| --- | --- | --- |
| `red/spec.log` | 567071ba (stub `settleAnimations`, corrected spec) | 10 passed, 3 failed: in-flight transition, chained transition, loud timeout. The frozen control and the infinite-animation guard pass, as designed |
| `green/spec.log` | 1dcd1043 (the fix) | 13 passed (8 existing gate tests, 5 new) |
| `mutants.log`, `mutants/` | 1dcd1043 | 4 of 4 killed, each by a named test; `tests/` restored |
| `../../supervisor/w9-axe-settle-served-1`, `-2` | 1dcd1043 | authz + e2e served, CI=true (retries 1): 181 passed, 119 skipped, 0 unexpected, **0 flaky**, in both; skip ledger equal |

Mutants: M1 wait removed (killed by the in-flight and chained tests); M2 timeout swallowed (loud-failure test); M3 waits for infinite
animations (infinite test); M4 no re-check after the first quiet frames (chained test).

## Two mistakes in the spec, found by running it, kept in history
1. First version landed the transition at 50%, where foreground equals background. Axe reports an identical pair as *incomplete*
   (needs review), not a violation, so the "frozen" control passed for the wrong reason. Now 40% (about 2:1).
2. The chained test listened for `border-color`, but `transitionend` names longhands (`border-top-color`), so it never chained and
   its first red was a false red. Fixed, and red regenerated at 567071ba.

## Not committed
`served.json` is 67 MB per run (axe attachments on every test). Its sha256 is in `served.json.sha256`; the gzip is on the machine that
ran it. `docker-run.log` is left out because the runner echoes the throwaway database password into it.

## What this does not prove
The served runs were green with 0 flaky, but the race was rare (one failure in a trial), so two clean runs do not show it is gone;
the deterministic spec does. Whether `settleAnimations` actually waited during the served runs was not measured.

## Rule it adds
A finite animation still running after 5 s fails the gate by name instead of letting axe sample a half-drawn frame. A product change
that adds a long animation (over 5 s) will trip it, which is the intended signal. Infinite and paused animations are audited as they stand.
