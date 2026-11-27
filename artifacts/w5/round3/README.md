# W5.1 round 3 evidence: the export (request half)

Branch `w5.1`. Review list: `docs/reviews/W5.1-round3.md`.

## How every log here was made

Every log is written by the committed script `run-evidence.sh`. Its **first line is the full `git rev-parse HEAD`**, and the script **refuses to run
unless `src/`, `tests/`, `db/`, `api/`, `setup.sh`, `bin/` and `.github/` are exactly what HEAD has** (no tracked change, no untracked file), so the stamp
names the tree that was tested. `pipefail` is on. Nothing is typed by hand; the old hand-written "HEAD x plus ..." lines are gone.

```sh
docker run -d --rm --name portico-w51-pg -p 127.0.0.1:55476:5432 -e POSTGRES_PASSWORD=pw postgres:16-alpine
PGHOST=127.0.0.1 PGPORT=55476 PGUSER=postgres PGPASSWORD=pw artifacts/w5/round3/run-evidence.sh <label> [step ...]
```

| Step | What it runs (exact) | Log |
| --- | --- | --- |
| `suite` | every migration, then `psql -f db/tests/export_job_test.sql` strictly (and, on a failure, again without stopping at the first, so every failing assertion is listed) | `<label>-suite.log` |
| `legacy` | `db/tests/export_legacy_and_concurrency_check.sh <empty db>` | `<label>-legacy.log` |
| `unique-red` | the same check against a 012 whose unique index is a plain index: it MUST fail | `<label>-unique-red.log` |
| `rollback` | `db/tests/rollback_012_check.sh <empty db>` | `<label>-rollback.log` |
| `deficient` | `db/tests/rollback_012_deficient_check.sh <prefix>` | `<label>-deficient.log` |
| `mutants` | `db/tests/export_012_mutants.sh <prefix> artifacts/w5/round3/mutant-patches`: every 012 body mutant, each killed by ITS NAMED assertion | `<label>-mutants.log` |
| `dotnet-exports` | `dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~StaffExportsTests, ...~ExportStoreTests, ...~ExportRefusalMappingTests" (joined with a pipe)` | `<label>-dotnet-exports.log` |
| `api-mutants` | `run-api-mutants.sh`: 8 API mutants as sha256-checked patches, each killed by its named test | `<label>-api-mutants.log` |
| `dotnet-full` / `dotnet-reverse` | the whole dotnet suite, forward / with `PORTICO_TEST_ORDER=reverse` | `<label>-dotnet-full.log`, `<label>-dotnet-reverse.log` |

* `red-*.log` were made at the commit that holds the round 3 tests and the compile-only visibility change (`Refusal` made `internal`), before any fix.
* `green-*.log` were made at the final head. `git diff <that commit> HEAD -- src tests db api setup.sh bin .github` is empty for the green logs: every later
  commit changes `artifacts/` only.

## Run it OUTSIDE a restrictive sandbox, and why

The dotnet steps need the Docker socket (Testcontainers), and the cap tests that share the suite start real Kestrel on loopback; under a macOS Seatbelt
sandbox the socket answers `Permission denied` and `mktemp -d` (used by several checks) is refused. No log here was produced under a sandbox.

## What changed against the round 2 evidence, and one thing found late

* **A defect the exact-seconds test found.** `Retry-After` on the 429 was always the 3600 s fallback: the database put the seconds in DETAIL, and
  Npgsql does not give a client the DETAIL of an error unless `Include Error Detail` is on (it can carry data, so it is off). The seconds are now in HINT
  as well (DETAIL stays the documented contract; the API reads HINT). The SQL suite pins both (`[X20]`, `[X20b]`); `[X20b]` has no red of its own, its red is
  the `retry-after-hint-dropped` mutant. The API test is `The_429_Retry_After_is_the_seconds_until_the_job_that_must_leave_the_window_does`: it is red in the red log
  (the old offset), and it failed AGAIN at the first green attempt with the fallback 3600, which is how the missing DETAIL was found.
* **The legacy-cleanup mutant is now killed by the check's own named FAIL** ("a legacy row is still open, complete or keyed after 012"), not by an index-build
  or validate crash: the plant has at most one open row per tenant and every complete row has a key, so a cleanup that does nothing still builds. The several-open-rows
  case (which must be closed before the unique index is built) runs in a scratch database and is named FAIL `A2`.
* **The open-cap race is deterministic.** O1 opens and holds its transaction (`pg_sleep(2)`); O2 and O3 start only after O1's own backend pid is seen running
  `pg_sleep`, and the check waits until BOTH are seen with `wait_event_type = 'Lock'` (their own pids only) before O1 commits. A pid file from an earlier round
  is removed first (a stale one made the first draft of part D watch a backend that no longer existed).
* **Mutants name their killer.** Each row of `db/tests/export_012_mutants.sh` carries the assertion (or check message) that must kill it; a different
  failure, a chain that does not build, or a survivor all count as NOT killed. The role mutant is split (request gate, 1st occurrence, `[X4]`; download gate,
  2nd occurrence, `[D8]`). The 24 h window literal (`[X21]`), the abandon-before-open-select order (`[X11]`), both ceilings, the Retry-After offset and the HINT are mutants too.
* `no_pin_delete.sql` is restored (012_down minus the pin delete, with the 4-argument signature) and the deficient check asserts that the red names exactly the
  two pin rows.

## Not fixed here, recorded (review item 12)

* **Owner uid versus `geteuid()`.** The export store directory is made private (0700) and the chmod fails for a non-owner, but the owner is not compared
  with the effective uid, and the claim-mail outbox has no such check either. W6's image runs as uid 10001; a startup refusal when the effective uid is 0 is the
  suggested follow-up.
* **A role-denied 403 is not audited** (the role filter answers before any handler or database call).
The supervisor records both in PILOT-READINESS.

## The residual window of a cap of 1 (database comment, said here too)

The partial unique index serialises two requests only while the winner's job is still OPEN when the loser wakes. If a worker finished it between the
winner's commit and the loser waking, the loser's insert would succeed and the cap of 1 would be exceeded by one. No worker exists yet; the worker half
must re-check. `export_legacy_and_concurrency_check.sh` part D proves the case that exists today.

## Merge onto 011 (numbers to use)

990: portico_app 12 pins, portico_auth 14, portico_scanner 6 (keep the static roles array). definer_008: S1a 33, S4c 34, **S5c 18** (the draft's 15 plus the three
export_job columns; the earlier "17" was wrong for the merged tree), plus the column-level pin for portico_definer on export_job. sessions_010 E2: 12, sorted.
Rollback order `012_down 990_down 011_down 010_down`; `rollback_011_check` step 2 is `012_down, 990_down, 011_down, 990_before_011` and step 5 is `011, 012, 990`.
`990_before_012.sql` is regenerated from the merged 990 minus the two export lines. These numbers are also in the 012 header.
