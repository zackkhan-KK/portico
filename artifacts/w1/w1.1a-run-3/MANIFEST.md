# W1.1a run 3 (008 amended in place)

Postgres 16.15 (`postgres:16` container, host psql 18.4), gate `db/tests/mutation_gate.sh` sha256 `3ea0ac39...` (unmodified).

| File | What |
| --- | --- |
| `gate-0-start-full/` | gate on a812762 as-is: CONTROL FAILED (exit 2): the gate's database-grant scan could not read 008's DO-block `revoke temporary` |
| `gate-1-start-full/` | same tree with 008's revoke written so the scan reads it (the only change): 54 mutants, 43 killed, 10 survived, 1 infra |
| `gate-2-inner/` | inner-loop run on the 008 set before the new tests were final |
| `red-1-new-tests-on-a812762-008.log` | new definer_008_test.sql against the a812762 008 (every failure is an assertion FAIL) |
| `red-2-exploit-on-004.log` | the live exploit (X1) against 001-007: the 3-arg call is accepted, the business is bound to the passed account, the audit row names it as actor |
| `red-3-rollback-check.log` | rollback check against a no-op down file and against a down file that resets search_path |
| `red-4-registration-guard.log` | `bin/check-registration.sh` against a temp copy with an unregistered suite, a non-`_test.sql` file, an orphan spec, an unlisted test project, and comment-only registration |
| `red-5-dotnet-lock-timeout-and-guard.log` | the new .NET tests before the 57014 mapping and the DbRoleGuard checks |
| `gate-3-full.console.log`, `../../mutation/20261126T230426Z-1f7c47f/` | FULL gate on the final tree |
| `gate-5-008-scope.console.log`, `../../mutation/20261126T230724Z-1f7c47f/` | gate filtered to everything 008 creates or alters (23 policies, 13 functions, 12 RLS tables) |
| `manual-mutant-begin_staff_login-*.log` | the begin_staff_login mutation applied by hand: killed by assertion FAIL [S1b] (owner) and [S3] (search_path) |
| `gate-4-fnfix-check*` | begin_staff_login alone: the gate's own expected-state string ignores lock_timeout, so it reports INFRA |
| `upgrade-from-74bc651.log` | a database that ran the first draft of 008, then this one: suite green (101) |
| `setup.log` | `./setup.sh`: 6 suites + rollback check, exit 0 |
| `dotnet/api-tests.trx`, `dotnet-summary.txt` | `dotnet test Portico.slnx`: 59/59 |
