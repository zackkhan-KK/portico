# Mutation gate 20261127T051527Z-18fec5b

| | |
|---|---|
| git SHA | 18fec5b |
| gate sha256 | 6b7e9155af64594a7bffbc2dca19a90088d020c1bedd35c79af38925289c7bfb |
| working tree (db/, setup.sh, gate) | DIRTY:  M db/tests/mutation_gate.sh; |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | <repo>/db/migrations |
| wall-clock | 71s |
| suites (from setup.sh) | 9 |
| control | 8 parallel copies, all green |
| scope | full |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 48 | 13 | 18 | 79 |
| mutated | 48 | 13 | 18 | 79 |
| killed | 45 | 13 | 15 | 88 |
| survived | 3 | 0 | 3 | 18 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

| grant-class mutants | E execute | W table write | R role bypassrls | D trigger drop |
|---|---|---|---|---|
| enumerated | 13 | 11 | 2 | 1 |
| mutated | 13 | 11 | 2 | 1 |
| killed | 2 | 11 | 2 | 0 |
| survived | 11 | 0 | 0 | 1 |
| inert | 0 | 0 | 0 | 0 |
| infra | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): column grants, default privileges, role attributes other than BYPASSRLS, table grants to roles other than portico_app, views, check constraints. Function EXECUTE grants, portico_app table write grants, BYPASSRLS and triggers are the grant classes above.

## Survivors (a suite-green mutant: untested control)

- policy contact_segment.staff_only ALL
- policy outreach_message.staff_only ALL
- policy outreach_recipient.staff_only ALL
- rls-table contact_segment
- rls-table outreach_message
- rls-table outreach_recipient
- grant-execute claim_business(uuid,text) to public
- grant-execute get_active_form(uuid,text) to public
- grant-execute issue_upload_intent(uuid,text,bigint,text) to public
- grant-execute list_active_forms(uuid) to public
- grant-execute public_submit(uuid,text,jsonb,jsonb,text[],text,inet) to public
- grant-execute record_auth_event(uuid,text,citext,inet,jsonb) to public
- grant-execute record_login_attempt(uuid,text,citext,boolean,inet) to public
- grant-execute resolve_business_login(uuid,citext) to public
- grant-execute resolve_session(uuid,text) to public
- grant-execute resolve_staff_login(uuid,citext) to public
- grant-execute resolve_tenant(text) to public
- drop-trigger business_touch on business

## Inert (the mutation changed nothing: control absent, nothing to test)

none
