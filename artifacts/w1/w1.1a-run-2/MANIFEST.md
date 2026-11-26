# W1.1a run 2 (008 rework a812762): tests green, superseded by user directive

**Tree tested:** a staged trial merge of `worktree-agent-a4cb4570d05d845f7` @ a812762 into `main` @ 1eef393.
The merge was aborted. No migration 008 has landed on main.

## Results

| Check | Result | File |
| --- | --- | --- |
| dotnet build / test | clean / 55/55 | build-summary.txt, api-tests.trx, dotnet-summary.txt |
| harness | 88 expected, 1 skipped, 0 unexpected | harness.json |
| setup.sh | exit 0, six suites 10/20/12/7/21/77 | setup.log, db-summary.txt |
| definer_008 on 001-008 applied twice | 77/77 | definer_008.log, migrate-twice.log |
| supervisor mutation red | `alter policy definer_select on business using (true)` makes A1 fail ("read 1 tenant B row from business") | red-mutation-business-select-true.log |
| supervisor registration-guard red | an unregistered dummy suite makes setup.sh exit 1, "SUITE REGISTRATION FAILED" | red-registration-guard.log |

## Reviews

| Reviewer | Verdict |
| --- | --- |
| sme-security | APPROVE |
| sme-qa | APPROVE |
| sme-database | still pending |

## Why superseded

The user's directive of 26 Nov adds the policy-mutation gate as a precondition for review, and changes A2:
`claim_business` loses its `p_account_id` parameter entirely, rather than validating it.
