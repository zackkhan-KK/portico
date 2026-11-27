# Mutation gate 20261127T174834Z-f6e0d323

| | |
|---|---|
| git SHA | f6e0d323 |
| gate sha256 | 1d2a3511ad950fab3da4a2440aa604d416f9dbe64c15062240b38e78f0931384 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a579236892cfbea36/.proof-green4/db/migrations |
| wall-clock | 260s |
| suites (from setup.sh) | 13 |
| control | 8 parallel copies, all green |
| scope | full |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 61 | 46 | 18 | 125 |
| mutated | 61 | 46 | 18 | 125 |
| killed | 58 | 46 | 15 | 119 |
| survived | 3 | 0 | 3 | 6 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

- policy contact_segment.staff_only ALL
- policy outreach_message.staff_only ALL
- policy outreach_recipient.staff_only ALL
- rls-table contact_segment
- rls-table outreach_message
- rls-table outreach_recipient

## Inert (the mutation changed nothing: control absent, nothing to test)

none
