# Mutation gate 20261127T061503Z-5ff7bbf

| | |
|---|---|
| git SHA | 5ff7bbf |
| gate sha256 | 9bd9093ac402dba2cd91954d38ccf0b0886525e1daef5db7b1017742031d3a83 |
| working tree (db/, setup.sh, gate) | DIRTY:  M db/tests/definer_008_test.sql; |
| postgres | PostgreSQL 16.15 on aarch64-unknown-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a4cb4570d05d845f7/db/migrations |
| wall-clock | 10s |
| suites (from setup.sh) | 10 |
| control | 3 parallel copies, all green |
| scope | FILTERED (filtered scope: 4 of 100 mutants): policies [export_job.staff_only] functions [export_request export_download_open] tables [export_job] |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 56 | 26 | 18 | 100 |
| mutated | 1 | 2 | 1 | 4 |
| killed | 1 | 2 | 1 | 4 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none
