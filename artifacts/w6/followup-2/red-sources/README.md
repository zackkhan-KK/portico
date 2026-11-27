# Red sources

Files a red record ran against, kept so the record can be reproduced. Nothing here is a proof log, and none is edited by hand after the run.

- `surfaces-before-round2.ts`: `tests/fixtures/surfaces.ts` as committed in 537f21d (the api:idempotency-conflict probe before round 2), with two textual changes so
  the harness spec can import it: `const idempotencyConflict = (): Surface['probe'] => async` became `export const idempotencyConflictProbe: Surface["probe"] = async`, and the
  map entry `probe: idempotencyConflict()` became `probe: idempotencyConflictProbe`. Record: `../r2-1-probe-loud-red.txt` (it lists this file as
  `tests/fixtures/surfaces-old-tmp.ts`, the name it had while it ran; its sha256 is the same as this file's).
  To reproduce: copy it to `tests/fixtures/surfaces-old-tmp.ts` and run
  `PROBE_MODULE=../fixtures/surfaces-old-tmp.ts npx playwright test harness/idempotency-probe.spec.ts --project=harness` from `tests/`, then delete the copy.
