# Mutation gate proofs

Each proof shows that one behaviour of `db/tests/mutation_gate.sh` is real. Run every command from
the repository root with a throwaway Postgres 16 (superuser) and the standard PG* variables set:

```
docker run -d --rm --name mg-proof-pg -e POSTGRES_PASSWORD=x -p 127.0.0.1::5432 postgres:16 \
  -c max_connections=200          # then: docker port mg-proof-pg
export PGHOST=127.0.0.1 PGPORT=<port from docker port> PGUSER=postgres PGPASSWORD=x
P=artifacts/mutation/proofs
```

Fixtures live only under `proofs/*/fixture/`. Each `setup-*.sh` is a copy of `setup.sh` with one extra
`SUITES` line whose file sits next to the copy (the gate resolves a relative suite path against
`db/tests`, then against the directory of `--setup-file`). Nothing here is registered in the real
`setup.sh` and nothing is in `db/tests/`. Outputs: `--out-root` run directories and `output.txt`.

| proof | what it shows | command | expected |
|---|---|---|---|
| a | wrong expected count in the control | `db/tests/mutation_gate.sh --setup-file $P/a-broken-control/fixture/setup-a.sh` (a copy of `setup.sh` with `hardening_005` expecting 13) | exit 2, CONTROL FAILED |
| b | a tested policy is killed | `db/tests/mutation_gate.sh --only-policy business.business_access --only-policy submission.submission_access` | exit 0, both killed by `isolation` |
| c | a function mutant is killed | `mkdir -p $TMPDIR/mig-c && cp db/migrations/*.sql $P/c-function-killed/fixture/008_proof_definer_owner.sql $TMPDIR/mig-c/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-c --setup-file $P/c-function-killed/fixture/setup-c.sh --only-function resolve_tenant` | exit 0, killed by `definer_owner_proof` |
| d | an infrastructure failure is not a kill | `db/tests/mutation_gate.sh --setup-file $P/d-infra-not-killed/fixture/setup-d.sh --only-policy form_definition.form_definition_access` | exit 3, errors.txt, 0 killed |
| e | SUITES parse is strict | `db/tests/mutation_gate.sh --setup-file $P/e-suites-parse/fixture/setup-e.sh` | exit 3, parse mismatch |
| f | filters are exact | `db/tests/mutation_gate.sh --only-policy 'business.*' --only-policy tenant.tenant_staff_only` | exit 64 |
| g | a plain exception (no `FAIL `) is INFRA | `db/tests/mutation_gate.sh --setup-file $P/g-boom-not-killed/fixture/setup-g.sh --only-policy contact_segment.staff_only` | exit 3, 0 killed |
| h | a kill that does not reproduce is INFRA | `MG_H_MARKER=$TMPDIR/mg-h-marker.$$ db/tests/mutation_gate.sh --setup-file $P/h-no-reproduce/fixture/setup-h.sh --only-policy contact_segment.staff_only` (use a fresh marker path every time) | exit 3, "kill did not reproduce" |
| i | objects outside public are refused | `mkdir -p $TMPDIR/mig-i && cp db/migrations/*.sql $P/i-non-public-schema/fixture/009_proof_other_schema.sql $TMPDIR/mig-i/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-i` | exit 3, "does not yet cover" |
| j | flake statistics (mode A: control, mode B: mutant only; N = `--confirm-runs`) | see `j-coin-flip/RESULTS.txt` for the exact loops | see RESULTS.txt |
| k | a function with `search_path` plus another setting (`lock_timeout`) is mutated and classified, not INFRA | `mkdir -p $TMPDIR/mig-k && cp db/migrations/*.sql $P/k-function-extra-setting/fixture/008_proof_function_settings.sql $TMPDIR/mig-k/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-k --setup-file $P/k-function-extra-setting/fixture/setup-k.sh --only-function proof_guarded` | exit 0, KILLED; before the fix `red-before-fix.txt`: INFRA, exit 3 |
| l | SIGINT mid-run | `$P/l-interrupt/run.sh` | gate exits 130, no `mg_<prefix>_` database or session left |

Known limit (also printed in every SUMMARY.md): database-level changes that a migration builds inside a
DO block, for example `revoke temporary on database` via `format(... current_database())`, are not seen by
the migration scan, so they are not re-applied to clones. The gate warns when a migration mentions
`current_database`.

`--require-full` (CI): `db/tests/mutation_gate.sh --require-full --only-policy tenant.tenant_staff_only`
exits 64. A filtered run prints `(filtered scope: N of M mutants)` on stdout and in its final line.

Stop the container afterwards: `docker stop mg-proof-pg`.
