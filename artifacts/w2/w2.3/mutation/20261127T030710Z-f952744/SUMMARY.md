# Mutation gate 20261127T030710Z-f952744

| | |
|---|---|
| git SHA | f952744 |
| gate sha256 | 9bd9093ac402dba2cd91954d38ccf0b0886525e1daef5db7b1017742031d3a83 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/db/migrations |
| wall-clock | 17s |
| suites (from setup.sh) | 9 |
| control | 3 parallel copies, all green |
| scope | FILTERED (filtered scope: 12 of 86 mutants): policies [upload_intent.definer_delete submission_document.definer_select submission_document.definer_update] functions [issue_upload_intent public_submit list_tenant_ids list_unconsumed_upload_keys delete_unconsumed_upload_keys set_document_scan_status] tables [upload_intent submission_document submission] |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 51 | 17 | 18 | 86 |
| mutated | 3 | 6 | 3 | 12 |
| killed | 0 | 6 | 3 | 9 |
| survived | 3 | 0 | 0 | 3 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

- policy submission_document.definer_select SELECT
- policy submission_document.definer_update UPDATE
- policy upload_intent.definer_delete DELETE

## Inert (the mutation changed nothing: control absent, nothing to test)

none
