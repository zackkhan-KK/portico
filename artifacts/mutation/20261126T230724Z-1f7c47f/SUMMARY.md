# Mutation gate 20261126T230724Z-1f7c47f

| | |
|---|---|
| git SHA | 1f7c47f |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a4cb4570d05d845f7/db/migrations |
| wall-clock | 68s |
| suites (from setup.sh) | 6 |
| control | 6 parallel copies, all green |
| scope | filtered: policies [app_session.definer_select audit_event.definer_insert audit_event.definer_insert_actor_type business.definer_insert business.definer_insert_account_in_tenant business.definer_select business.definer_update business.definer_update_account_in_tenant business_account.definer_select claim_token.definer_select claim_token.definer_update form_definition.definer_select login_attempt.definer_insert login_attempt.definer_select staff_user.definer_select staff_user.definer_update submission.definer_insert submission.definer_select submission_document.definer_insert tenant.definer_select upload_intent.definer_insert upload_intent.definer_select upload_intent.definer_update] functions [resolve_tenant get_active_form list_active_forms issue_upload_intent public_submit claim_business resolve_staff_login resolve_business_login resolve_session record_login_attempt record_auth_event begin_staff_login record_staff_login_failure] tables [tenant staff_user business_account business claim_token form_definition submission submission_document upload_intent app_session login_attempt audit_event] |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 42 | 13 | 18 | 73 |
| mutated | 23 | 13 | 12 | 48 |
| killed | 23 | 12 | 12 | 47 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 1 | 0 | 1 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none

## Infra / gate errors (never counted as killed)

- function begin_staff_login(uuid,citext) | post-mutation state 'postgres|{search_path=public,lock_timeout=3s}' != expected 'postgres|{search_path=public}'
