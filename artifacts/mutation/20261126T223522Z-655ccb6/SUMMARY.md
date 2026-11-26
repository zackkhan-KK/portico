# Mutation gate 20261126T223522Z-655ccb6

| | |
|---|---|
| git SHA | 655ccb6 |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| wall-clock | 16s |
| suites (from setup.sh) | 5 |
| scope | full |
| policies in public (enumerated / mutated) | 19 / 19 |
| security definer functions in public (enumerated / mutated) | 13 / 13 |
| mutants run | 32 |
| killed | 9 (policies 9, functions 0) |
| survived | 23 (policies 10, functions 13) |
| gate errors | 0 |

Control: every suite green on an unmutated clone (see control.log).
Database-level statements re-applied after each clone: none found in migrations.

## Survivors (untested controls)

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
- function claim_business(uuid,text,uuid)
- function get_active_form(uuid,text)
- function issue_upload_intent(uuid,text,bigint,text)
- function list_active_forms(uuid)
- function public_submit(uuid,text,jsonb,jsonb,text[],text,inet)
- function record_auth_event(uuid,text,citext,inet,jsonb)
- function record_login_attempt(uuid,text,citext,boolean,inet)
- function record_staff_login_failure(uuid,uuid)
- function resolve_business_login(uuid,citext)
- function resolve_session(uuid,text)
- function resolve_staff_login(uuid,citext)
- function resolve_tenant(text)
