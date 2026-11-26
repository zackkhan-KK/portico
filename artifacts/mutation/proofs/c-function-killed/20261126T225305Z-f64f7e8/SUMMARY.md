# Mutation gate 20261126T225305Z-f64f7e8

| | |
|---|---|
| git SHA | f64f7e8 |
| gate sha256 | 3ea0ac39adfe3b2d2dd2a497dafee59ea0b1b5222e90a4d205f7ff7fcd096282 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /tmp/claude-501/mig-c |
| wall-clock | 6s |
| suites (from setup-c.sh) | 6 |
| control | 8 parallel copies, all green |
| scope | filtered: policies [] functions [resolve_tenant] tables [] |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 20 | 13 | 18 | 51 |
| mutated | 0 | 1 | 0 | 1 |
| killed | 0 | 1 | 0 | 1 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: none found in migrations.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none
