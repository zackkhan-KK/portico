# Mutation gate 20261126T230426Z-1f7c47f

| | |
|---|---|
| git SHA | 1f7c47f |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a4cb4570d05d845f7/db/migrations |
| wall-clock | 75s |
| suites (from setup.sh) | 6 |
| control | 6 parallel copies, all green |
| scope | full |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 42 | 13 | 18 | 73 |
| mutated | 42 | 13 | 18 | 73 |
| killed | 37 | 12 | 13 | 62 |
| survived | 5 | 0 | 5 | 10 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 1 | 0 | 1 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

- policy auth_token.staff_only ALL
- policy contact_segment.staff_only ALL
- policy export_job.staff_only ALL
- policy outreach_message.staff_only ALL
- policy outreach_recipient.staff_only ALL
- rls-table auth_token
- rls-table contact_segment
- rls-table export_job
- rls-table outreach_message
- rls-table outreach_recipient

## Inert (the mutation changed nothing: control absent, nothing to test)

none

## Infra / gate errors (never counted as killed)

- function begin_staff_login(uuid,citext) | post-mutation state 'postgres|{search_path=public,lock_timeout=3s}' != expected 'postgres|{search_path=public}'
