# Mutation gate 20261126T225533Z-04b3091

| | |
|---|---|
| git SHA | 04b3091 (working tree has uncommitted changes under db/ or setup.sh) |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| wall-clock | 35s |
| suites (from setup.sh) | 6 |
| scope | filtered: policies [business.definer_update_account_in_tenant business.definer_update business.definer_select business.definer_insert_account_in_tenant business.definer_insert submission.definer_select submission.definer_insert tenant.definer_select upload_intent.definer_update upload_intent.definer_select upload_intent.definer_insert staff_user.definer_update staff_user.definer_select business_account.definer_select claim_token.definer_update claim_token.definer_select form_definition.definer_select submission_document.definer_insert app_session.definer_select login_attempt.definer_select login_attempt.definer_insert audit_event.definer_insert_actor_type audit_event.definer_insert] functions [resolve_tenant get_active_form list_active_forms issue_upload_intent public_submit claim_business resolve_staff_login resolve_business_login resolve_session record_login_attempt record_auth_event begin_staff_login record_staff_login_failure] |
| policies in public (enumerated / mutated) | 42 / 23 |
| security definer functions in public (enumerated / mutated) | 13 / 13 |
| mutants run | 36 |
| killed | 35 (policies 23, functions 12) |
| survived | 0 (policies 0, functions 0) |
| gate errors | 1 |

Control: every suite green on an unmutated clone (see control.log).
Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.

## Survivors (untested controls)

none

## Gate errors (not counted as killed or survived)

- function begin_staff_login(uuid,citext) | post-mutation function state 'postgres|{search_path=public,lock_timeout=3s}' != expected 'postgres|{search_path=public}'
