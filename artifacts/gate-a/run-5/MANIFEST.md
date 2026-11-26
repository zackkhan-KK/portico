# Gate A run 5: artifacts

**Tree tested:** an uncommitted trial merge of `worktree-agent-afefe28f81b4ed702` @ 47410b6 into
`w0-app-skeleton` @ ad9bdec. The merge was then aborted, because `sme-qa` rejected the
concurrency tests (see docs/GATE-A-REVIEW.md, run 5). These results describe that tree, not HEAD.

**Run:** 2026-11-26, local macOS, by the supervisor session.

## Results (each line is backed by a file in this directory)

| Check | Result | File |
| --- | --- | --- |
| `dotnet test Portico.slnx` | 45 passed, 0 failed, 0 skipped | api-tests.trx, dotnet-summary.txt |
| Playwright `--project=harness --project=db` | 88 expected, 1 skipped, 0 unexpected, 0 flaky | harness.json, harness-summary.txt |
| `./setup.sh` (4 suites) | exit 0; 10/10, 20/20, 12/12, 7/7 | setup.log, setup-summary.txt |
| 001-007 applied twice on one DB | no failures | migrate-twice.log |
| staff_login_007 on that DB | exit 0, 21 passes | staff_login_007.log |
| Postgres | see postgres-version.txt (server version + image digest) | postgres-version.txt |

## Tool versions

- dotnet 10.0.300
- node v26.9.0
- psql 18.4

## Reproduce

```
dotnet test Portico.slnx --logger "trx;LogFileName=api-tests.trx" --results-directory <dir>
cd tests && PLAYWRIGHT_JSON_OUTPUT_NAME=<dir>/harness.json npx playwright test --project=harness --project=db --reporter=json
PG*=<throwaway postgres:16> ./setup.sh
```

Note: `api-tests.trx` and `harness.json` contain local absolute paths and the machine user name.
