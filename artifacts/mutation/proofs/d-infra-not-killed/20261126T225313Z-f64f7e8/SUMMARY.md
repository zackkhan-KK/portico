# Mutation gate 20261126T225313Z-f64f7e8

| | |
|---|---|
| git SHA | f64f7e8 |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a60c8026580586f79/db/migrations |
| wall-clock | 6s |
| suites (from setup-d.sh) | 5 |
| control | 8 parallel copies, all green |
| scope | filtered: policies [form_definition.form_definition_access] functions [] tables [] |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 19 | 13 | 18 | 50 |
| mutated | 1 | 0 | 0 | 1 |
| killed | 0 | 0 | 0 | 0 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 1 | 0 | 0 | 1 |

Database-level statements re-applied after each clone: none found in migrations.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none

## Infra / gate errors (never counted as killed)

- policy form_definition.form_definition_access ALL | hardening_005: extra seed /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a60c8026580586f79/artifacts/mutation/proofs/d-infra-not-killed/fixture/infra_seed.sql failed (psql exit 3): psql:infra_seed.sql:9: ERROR:  simulated infrastructure failure: seed could not be loaded
