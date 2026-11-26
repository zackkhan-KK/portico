# Mutation gate 20261126T231326Z-3c37e62

| | |
|---|---|
| git SHA | 3c37e62 |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | DIRTY:  M setup.sh;?? db/tests/control_coverage_test.sql; |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /tmp/claude/w1/db/migrations |
| wall-clock | 28s |
| suites (from setup.sh) | 6 |
| control | 4 parallel copies, all green |
| scope | filtered: policies [app_session.staff_only auth_token.staff_only login_attempt.staff_only claim_token.staff_only submission_document.submission_document_access upload_intent.upload_intent_staff] functions [] tables [app_session auth_token login_attempt claim_token submission_document upload_intent] |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 42 | 13 | 18 | 73 |
| mutated | 6 | 0 | 6 | 12 |
| killed | 6 | 0 | 6 | 12 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none
