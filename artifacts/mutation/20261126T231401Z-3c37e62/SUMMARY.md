# Mutation gate 20261126T231401Z-3c37e62

| | |
|---|---|
| git SHA | 3c37e62 |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | DIRTY:  M setup.sh;?? db/tests/control_coverage_test.sql; |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a59b40819afb82d5a/db/migrations |
| wall-clock | 102s |
| suites (from setup.sh) | 6 |
| control | 4 parallel copies, all green |
| scope | full |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 19 | 13 | 18 | 50 |
| mutated | 19 | 13 | 18 | 50 |
| killed | 15 | 0 | 14 | 29 |
| survived | 4 | 2 | 4 | 10 |
| inert (control absent) | 0 | 11 | 0 | 11 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: none found in migrations.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

- policy contact_segment.staff_only ALL
- policy export_job.staff_only ALL
- policy outreach_message.staff_only ALL
- policy outreach_recipient.staff_only ALL
- function begin_staff_login(uuid,citext)
- function record_staff_login_failure(uuid,uuid)
- rls-table contact_segment
- rls-table export_job
- rls-table outreach_message
- rls-table outreach_recipient

## Inert (the mutation changed nothing: control absent, nothing to test)

- function claim_business(uuid,text,uuid) | state unchanged by the mutation: postgres|{search_path=public}
- function get_active_form(uuid,text) | state unchanged by the mutation: postgres|{search_path=public}
- function issue_upload_intent(uuid,text,bigint,text) | state unchanged by the mutation: postgres|{search_path=public}
- function list_active_forms(uuid) | state unchanged by the mutation: postgres|{search_path=public}
- function public_submit(uuid,text,jsonb,jsonb,text[],text,inet) | state unchanged by the mutation: postgres|{search_path=public}
- function record_auth_event(uuid,text,citext,inet,jsonb) | state unchanged by the mutation: postgres|{search_path=public}
- function record_login_attempt(uuid,text,citext,boolean,inet) | state unchanged by the mutation: postgres|{search_path=public}
- function resolve_business_login(uuid,citext) | state unchanged by the mutation: postgres|{search_path=public}
- function resolve_session(uuid,text) | state unchanged by the mutation: postgres|{search_path=public}
- function resolve_staff_login(uuid,citext) | state unchanged by the mutation: postgres|{search_path=public}
- function resolve_tenant(text) | state unchanged by the mutation: postgres|{search_path=public}
