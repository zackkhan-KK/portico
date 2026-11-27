# Mutation gate 20261126T224434Z-04b3091

| | |
|---|---|
| git SHA | 04b3091 (working tree has uncommitted changes under db/ or setup.sh) |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| wall-clock | 69s |
| suites (from setup.sh) | 6 |
| scope | full |
| policies in public (enumerated / mutated) | 41 / 41 |
| security definer functions in public (enumerated / mutated) | 13 / 13 |
| mutants run | 54 |
| killed | 43 (policies 31, functions 12) |
| survived | 10 (policies 10, functions 0) |
| gate errors | 1 |

Control: every suite green on an unmutated clone (see control.log).
Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.

## Survivors (untested controls)

- policy auth_token.staff_only ALL
- policy business.definer_update UPDATE
- policy claim_token.definer_update UPDATE
- policy contact_segment.staff_only ALL
- policy export_job.staff_only ALL
- policy outreach_message.staff_only ALL
- policy outreach_recipient.staff_only ALL
- policy staff_user.definer_update UPDATE
- policy tenant.definer_select SELECT
- policy upload_intent.definer_update UPDATE

## Gate errors (not counted as killed or survived)

- function begin_staff_login(uuid,citext) | post-mutation function state 'postgres|{search_path=public,lock_timeout=3s}' != expected 'postgres|{search_path=public}'
