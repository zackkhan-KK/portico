# Mutation gate 20261126T233049Z-dde2f8f

| | |
|---|---|
| git SHA | dde2f8f |
| gate sha256 | 9bd9093ac402dba2cd91954d38ccf0b0886525e1daef5db7b1017742031d3a83 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a60c8026580586f79/db/migrations |
| wall-clock | 27s |
| suites (from setup.sh) | 5 |
| control | 8 parallel copies, all green |
| scope | full |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 19 | 13 | 18 | 50 |
| mutated | 19 | 13 | 18 | 50 |
| killed | 9 | 0 | 8 | 17 |
| survived | 10 | 2 | 10 | 22 |
| inert (control absent) | 0 | 11 | 0 | 11 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: none found in migrations.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

- policy app_session.staff_only ALL
- policy auth_token.staff_only ALL
- policy claim_token.staff_only ALL
- policy contact_segment.staff_only ALL
- policy export_job.staff_only ALL
- policy login_attempt.staff_only ALL
- policy outreach_message.staff_only ALL
- policy outreach_recipient.staff_only ALL
- policy submission_document.submission_document_access ALL
- policy upload_intent.upload_intent_staff ALL
- function begin_staff_login(uuid,citext)
- function record_staff_login_failure(uuid,uuid)
- rls-table app_session
- rls-table auth_token
- rls-table claim_token
- rls-table contact_segment
- rls-table export_job
- rls-table login_attempt
- rls-table outreach_message
- rls-table outreach_recipient
- rls-table submission_document
- rls-table upload_intent

## Inert (the mutation changed nothing: control absent, nothing to test)

- function claim_business(uuid,text,uuid) | state unchanged by the mutation: postgres|search_path=public
- function get_active_form(uuid,text) | state unchanged by the mutation: postgres|search_path=public
- function issue_upload_intent(uuid,text,bigint,text) | state unchanged by the mutation: postgres|search_path=public
- function list_active_forms(uuid) | state unchanged by the mutation: postgres|search_path=public
- function public_submit(uuid,text,jsonb,jsonb,text[],text,inet) | state unchanged by the mutation: postgres|search_path=public
- function record_auth_event(uuid,text,citext,inet,jsonb) | state unchanged by the mutation: postgres|search_path=public
- function record_login_attempt(uuid,text,citext,boolean,inet) | state unchanged by the mutation: postgres|search_path=public
- function resolve_business_login(uuid,citext) | state unchanged by the mutation: postgres|search_path=public
- function resolve_session(uuid,text) | state unchanged by the mutation: postgres|search_path=public
- function resolve_staff_login(uuid,citext) | state unchanged by the mutation: postgres|search_path=public
- function resolve_tenant(text) | state unchanged by the mutation: postgres|search_path=public
