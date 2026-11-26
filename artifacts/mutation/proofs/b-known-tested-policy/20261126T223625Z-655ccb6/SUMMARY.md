# Mutation gate 20261126T223625Z-655ccb6

| | |
|---|---|
| git SHA | 655ccb6 |
| postgres | PostgreSQL 16.15 (Debian 16.15-1.pgdg13+2) on aarch64-unknown-linux-gnu, compiled by gcc (Debian 14.2.0-19) 14.2.0, 64-bit |
| migration superuser | postgres |
| wall-clock | 6s |
| suites (from setup.sh) | 5 |
| scope | filtered: policies [business.business_access submission.submission_access] functions [] |
| policies in public (enumerated / mutated) | 19 / 2 |
| security definer functions in public (enumerated / mutated) | 13 / 0 |
| mutants run | 2 |
| killed | 2 (policies 2, functions 0) |
| survived | 0 (policies 0, functions 0) |
| gate errors | 0 |

Control: every suite green on an unmutated clone (see control.log).
Database-level statements re-applied after each clone: none found in migrations.

## Survivors (untested controls)

none
