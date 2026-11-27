# Mutation gate 20261126T233637Z-1788446

| | |
|---|---|
| git SHA | 1788446 |
| gate sha256 | 9bd9093ac402dba2cd91954d38ccf0b0886525e1daef5db7b1017742031d3a83 |
| working tree (db/, setup.sh, gate) | DIRTY:  M db/tests/mutation_gate.sh; |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/db/migrations |
| wall-clock | 40s |
| suites (from setup.sh) | 7 |
| control | 8 parallel copies, all green |
| scope | FILTERED (filtered scope: 48 of 73 mutants): policies [app_session.definer_select audit_event.definer_insert audit_event.definer_insert_actor_type business.definer_insert business.definer_insert_account_in_tenant business.definer_select business.definer_update business.definer_update_account_in_tenant business_account.definer_select claim_token.definer_select claim_token.definer_update form_definition.definer_select login_attempt.definer_insert login_attempt.definer_select staff_user.definer_select staff_user.definer_update submission.definer_insert submission.definer_select submission_document.definer_insert tenant.definer_select upload_intent.definer_insert upload_intent.definer_select upload_intent.definer_update] functions [resolve_tenant get_active_form list_active_forms issue_upload_intent public_submit claim_business resolve_staff_login resolve_business_login resolve_session record_login_attempt record_auth_event begin_staff_login record_staff_login_failure] tables [tenant staff_user business_account business claim_token form_definition submission submission_document upload_intent app_session login_attempt audit_event] |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 42 | 13 | 18 | 73 |
| mutated | 23 | 13 | 12 | 48 |
| killed | 23 | 13 | 12 | 48 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none
