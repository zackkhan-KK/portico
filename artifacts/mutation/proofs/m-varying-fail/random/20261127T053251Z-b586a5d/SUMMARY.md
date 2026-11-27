# Mutation gate 20261127T053251Z-b586a5d

| | |
|---|---|
| git SHA | b586a5d |
| gate sha256 | 6b7e9155af64594a7bffbc2dca19a90088d020c1bedd35c79af38925289c7bfb |
| working tree (db/, setup.sh, gate) | DIRTY:  M db/tests/write_split_009_test.sql; M setup.sh; |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | <repo>/db/migrations |
| wall-clock | 6s |
| suites (from setup-m-random.sh) | 7 |
| control | 8 parallel copies, all green |
| scope | FILTERED (filtered scope: 1 of 79 mutants): policies [contact_segment.staff_only] functions [] tables [] |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 48 | 13 | 18 | 79 |
| mutated | 1 | 0 | 0 | 1 |
| killed | 0 | 0 | 0 | 0 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 1 | 0 | 0 | 1 |

| grant-class mutants | E execute | W table write | R role bypassrls | D trigger drop |
|---|---|---|---|---|
| enumerated | 13 | 11 | 2 | 1 |
| mutated | 0 | 0 | 0 | 0 |
| killed | 0 | 0 | 0 | 0 |
| survived | 0 | 0 | 0 | 0 |
| inert | 0 | 0 | 0 | 0 |
| infra | 0 | 0 | 0 | 0 |

Database-level statements re-applied after each clone: see dbgrants.sql.
WARNING: a migration mentions current_database(); database-level changes made inside DO blocks are not detected by the scan.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): column grants, default privileges, role attributes other than BYPASSRLS, table grants to roles other than portico_app, views, check constraints. Function EXECUTE grants, portico_app table write grants, BYPASSRLS and triggers are the grant classes above.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none

## Infra / gate errors (never counted as killed)

- policy contact_segment.staff_only ALL | kill did not reproduce: varying_random (rerun 1 of 3: fail psql:varying_random_test.sql:13: ERROR:  FAIL varying assertion, observed value 157065); first run: psql:varying_random_test.sql:13: ERROR:  FAIL varying assertion, observed value 212483
