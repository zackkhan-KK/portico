# W1.1a run 1 (migration 008): tests green, review REJECT

**Tree tested:** a staged, uncommitted trial merge of `worktree-agent-a4cb4570d05d845f7` @ 74bc651 into `main` @ 5b1009d.
The merge was aborted after review, so these files describe that tree, not HEAD.

## Results

| Check | Result | File |
| --- | --- | --- |
| `dotnet test` | 52/52 | api-tests.trx, dotnet-summary.txt |
| Harness | 88 expected, 1 skipped, 0 unexpected; PGlite applies 001-008 | harness.json |
| `setup.sh` | exit 0, 10/20/12/7/21 | setup.log, db-summary.txt |
| definer_008 on 001-008 applied twice | exit 0, 48 passes | definer_008.log, migrate-twice.log |
| definer_008 on 001-007 (supervisor red run) | exit 3: S1 lists all 13 functions owned by postgres | red-definer_008-on-001-007.log |

## Reviews

| Reviewer | Verdict |
| --- | --- |
| sme-qa | REJECT: definer policy tenant bounds unproven, and a failed run leaks fixture rows |
| sme-database | conditional APPROVE |
| sme-security | APPROVE with two mediums |

The consolidated rework is in docs/GATE-A-REVIEW.md.
