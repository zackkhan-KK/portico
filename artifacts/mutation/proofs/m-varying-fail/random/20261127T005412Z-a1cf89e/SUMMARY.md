# Mutation gate 20261127T005412Z-a1cf89e

| | |
|---|---|
| git SHA | a1cf89e |
| gate sha256 | 8fae38da460d6c258319482545e6c41d0940efeec1c19d19f78cf760e8be1ab9 |
| working tree (db/, setup.sh, gate) | clean |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| migrations | /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a60c8026580586f79/db/migrations |
| wall-clock | 5s |
| suites (from setup-m-random.sh) | 7 |
| control | 8 parallel copies, all green |
| scope | FILTERED (filtered scope: 1 of 50 mutants): policies [contact_segment.staff_only] functions [] tables [] |
| kill confirmation | 3 rerun(s) on fresh clones, same assertion line each time |

| | policies | functions | RLS tables | total |
|---|---|---|---|---|
| enumerated in public | 19 | 13 | 18 | 50 |
| mutated | 1 | 0 | 0 | 1 |
| killed | 0 | 0 | 0 | 0 |
| survived | 0 | 0 | 0 | 0 |
| inert (control absent) | 0 | 0 | 0 | 0 |
| infra / gate errors | 1 | 0 | 0 | 1 |

Database-level statements re-applied after each clone: none found in migrations.
Limit: database-level changes made inside DO blocks (for example revoke temporary on database built with format(... current_database())) are NOT seen by the migration scan, so they are not re-applied to clones.

Flakes: a suite that flakes independently of the mutation is caught by the parallel control. A flake that fires only on the mutant cannot be told apart from a real kill by sampling; 3 confirmation rerun(s) only make a false kill improbable (about p^4 for a flake that fires with probability p). Zero is not claimed.

Out of scope (not mutated): table and column grants, function EXECUTE grants, default privileges, role attributes (e.g. NOBYPASSRLS), views, triggers, constraints.

## Survivors (a suite-green mutant: untested control)

none

## Inert (the mutation changed nothing: control absent, nothing to test)

none

## Infra / gate errors (never counted as killed)

- policy contact_segment.staff_only ALL | kill did not reproduce: varying_random (rerun 1 of 3: fail psql:varying_random_test.sql:13: ERROR:  FAIL varying assertion, observed value 149272); first run: psql:varying_random_test.sql:13: ERROR:  FAIL varying assertion, observed value 298999
