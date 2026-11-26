# W7 run 1 (control_coverage, 11310b8): supervisor reproduction on a trial merge into main

**Tree:** a staged merge of `worktree-agent-a59b40819afb82d5a` @ 11310b8 into `main` @ 65a5125. This is exactly the tree of the merge commit.

| Check | Result | File |
| --- | --- | --- |
| `setup.sh` | exit 0, 6 suites (10/20/12/7/21/165) | setup.log, summary.txt |
| Filtered gate (6 policies + 6 RLS tables) | 12 mutants, 12 killed, 0 survived, 0 inert, 0 infra, exit 0 | gate-filtered/, gate-filtered.out |
| Full gate | 50 mutants, 29 killed, 10 survived, 11 inert, 0 infra, exit 1; control green with 6 suites in 8 copies | gate-full/, gate-full.out |

The first filtered attempt exited 64 because of a supervisor invocation error. zsh did not split the flag string, so
the gate rejected it as a usage error. It was re-run with an argv array. Both outcomes are recorded in summary.txt.

The 10 survivors are the 8 documented backlog mutants (NOTES §6) plus `begin_staff_login` and
`record_staff_login_failure`, which W1's migration 008 owns.

## Correction to the agent's `artifacts/w7/direct-red.log` (sme-qa finding 1)
- Two entries are labelled with write assertions that did not fire. The heading "W7: auth_token WITH CHECK widened" actually
  failed at `[W2 auth_token]`, and "W5: claim_token WITH CHECK widened" actually failed at `[W4 claim_token]`.
- The write assertions shown red by hand are W2 (`app_session`, `auth_token`) and W4 (`submission_document`, `claim_token`).
- W3, W5-W14 are NOT independently shown red. The policies are single FOR ALL policies, so W2 fires first.
- The 12 mutant kills stand, because R2 kills each of them. Showing the write assertions red, using split-policy
  neuters, is part of W7 round 2.
