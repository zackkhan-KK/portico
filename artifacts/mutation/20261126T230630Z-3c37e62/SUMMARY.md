# Mutation gate 20261126T230630Z-3c37e62

| | |
|---|---|
| git SHA | 3c37e62 |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a59b40819afb82d5a/db/migrations |
| wall-clock | 10s |
| suites (from setup.sh) | 5 |
| control | 4 parallel copies, all green |
| scope | filtered: policies [app_session.staff_only auth_token.staff_only login_attempt.staff_only claim_token.staff_only submission_document.submission_document_access upload_intent.upload_intent_staff] functions [] tables [app_session auth_token login_attempt claim_token submission_document upload_intent] |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 19 | 13 | 18 | 50 |
| mutated | 6 | 0 | 6 | 12 |
| killed | 0 | 0 | 0 | 0 |
| survived | 6 | 0 | 6 | 12 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: none found in migrations.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

- policy app_session.staff_only ALL
- policy auth_token.staff_only ALL
- policy claim_token.staff_only ALL
- policy login_attempt.staff_only ALL
- policy submission_document.submission_document_access ALL
- policy upload_intent.upload_intent_staff ALL
- rls-table app_session
- rls-table auth_token
- rls-table claim_token
- rls-table login_attempt
- rls-table submission_document
- rls-table upload_intent

## Inert (the mutation changed nothing: control absent, nothing to test)

none
