# Gate A run 6: PASS

**Tree tested:** `88ae8647c5132a1bdc154b44305250f766e04188`, which is exactly the tree of merge commit `21bd06c`
on `w0-app-skeleton`. That is W0 fix 84e2e30 merged onto ad9bdec. The tests ran on the staged merge, and the
tree was confirmed identical after commit. These artifact files were untracked during the run, so they are not part of that tree.

**Run:** 2026-11-26, local macOS, by the supervisor session.

## Results

| Check | Result | File |
| --- | --- | --- |
| `dotnet build` | 0 warnings, 0 errors | build-summary.txt |
| `dotnet test Portico.slnx` | 52 passed, 0 failed, 0 skipped | api-tests.trx, dotnet-summary.txt |
| Playwright `--project=harness --project=db` | 88 expected, 1 skipped (colour tokens), 0 unexpected, 0 flaky | harness.json, harness-summary.txt |
| `./setup.sh` | exit 0: isolation 10/10, security_003 20/20, hardening_005 12/12, auth_audit_006 7/7 | setup.log, setup-summary.txt |
| 001-007 applied twice on one DB | no failures | migrate-twice.log |
| staff_login_007 | exit 0, 21 passes | staff_login_007.log |
| **Red proof (supervisor, independent)** | both `BeginAttemptAsync` call sites commented out: 5/5 lock tests FAIL, bursts get 30 guesses instead of 10; file restored byte-identical | red-proof-without-begin_staff_login.txt |
| Postgres | server version + image digest | postgres-version.txt |

## Tool versions

- dotnet 10.0.300
- node v26.9.0
- psql 18.4

## Reviews

- 47410b6 (code): sme-security, sme-database and sme-api APPROVE.
- 84e2e30 (tests only): sme-qa APPROVE.
- 007: independently approved by the user (70/70 on the database suites).

`api-tests.trx` and `harness.json` contain local absolute paths and the machine user name.
