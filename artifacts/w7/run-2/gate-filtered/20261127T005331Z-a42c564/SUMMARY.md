# Mutation gate 20261127T005331Z-a42c564

| | |
|---|---|
| git SHA | a42c564 |
| gate sha256 | 9bd9093ac402dba2cd91954d38ccf0b0886525e1daef5db7b1017742031d3a83 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a59b40819afb82d5a/db/migrations |
| wall-clock | 18s |
| suites (from setup.sh) | 7 |
| control | 4 parallel copies, all green |
| scope | FILTERED (filtered scope: 10 of 56 mutants): policies [submission.submission_select submission.submission_insert submission.submission_update submission.submission_insert_staff_only submission.submission_update_staff_only submission_document.submission_document_select submission_document.submission_document_insert submission_document.submission_document_insert_staff_only] functions [] tables [submission submission_document] |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 25 | 13 | 18 | 56 |
| mutated | 8 | 0 | 2 | 10 |
| killed | 8 | 0 | 2 | 10 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: none found in migrations.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none
