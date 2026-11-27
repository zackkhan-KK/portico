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
| f, f-rf | filters are exact; `--require-full` with a filter exits 64 (f-rf: `db/tests/mutation_gate.sh --require-full --only-policy tenant.tenant_staff_only`) | `db/tests/mutation_gate.sh --only-policy 'business.*' --only-policy tenant.tenant_staff_only` | exit 64 |
| g | a plain exception (no `FAIL `) is INFRA | `db/tests/mutation_gate.sh --setup-file $P/g-boom-not-killed/fixture/setup-g.sh --only-policy contact_segment.staff_only` | exit 3, 0 killed |
| h | a kill that does not reproduce is INFRA | `MG_H_MARKER=$TMPDIR/mg-h-marker.$$ db/tests/mutation_gate.sh --setup-file $P/h-no-reproduce/fixture/setup-h.sh --only-policy contact_segment.staff_only` (use a fresh marker path every time) | exit 3, "kill did not reproduce" |
| i | objects outside public are refused | `mkdir -p $TMPDIR/mig-i && cp db/migrations/*.sql $P/i-non-public-schema/fixture/009_proof_other_schema.sql $TMPDIR/mig-i/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-i` | exit 3, "does not yet cover" |
| j | flake statistics (mode A: control, mode B: mutant only; N = `--confirm-runs`) | see `j-coin-flip/RESULTS.txt` for the exact loops | see RESULTS.txt |
| k | a function with `search_path` plus another setting (`lock_timeout`) is mutated and classified, not INFRA | `mkdir -p $TMPDIR/mig-k && cp db/migrations/*.sql $P/k-function-extra-setting/fixture/008_proof_function_settings.sql $TMPDIR/mig-k/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-k --setup-file $P/k-function-extra-setting/fixture/setup-k.sh --only-function proof_guarded` | exit 0, KILLED; before the fix `red-before-fix.txt`: INFRA, exit 3 |
| k2 | a function with NO `search_path` (only `lock_timeout`) is mutated and classified | `mkdir -p $TMPDIR/mig-k2 && cp db/migrations/*.sql $P/k2-function-no-search-path/fixture/009_proof_no_search_path.sql $TMPDIR/mig-k2/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-k2 --setup-file $P/k2-function-no-search-path/fixture/setup-k2.sh --only-function proof_nosp` | exit 0, KILLED |
| k3 | a function with `search_path` plus TWO other settings is mutated and classified | `mkdir -p $TMPDIR/mig-k3 && cp db/migrations/*.sql $P/k3-function-two-settings/fixture/009_proof_two_settings.sql $TMPDIR/mig-k3/ && db/tests/mutation_gate.sh --migrations-dir $TMPDIR/mig-k3 --setup-file $P/k3-function-two-settings/fixture/setup-k3.sh --only-function proof_two` | exit 0, KILLED |
| l | SIGINT mid-run | `$P/l-interrupt/run.sh INT` | gate exits 130, no `mg_<prefix>_` database or session left |
| l-HUP | SIGHUP mid-run | `$P/l-interrupt/run.sh HUP` | gate exits 129, nothing left behind |
| m | the "same assertion line" rule: a mutant-only FAIL whose text varies is INFRA; a varying UUID is normalised | random: `db/tests/mutation_gate.sh --setup-file $P/m-varying-fail/fixture/setup-m-random.sh --only-policy contact_segment.staff_only`; uuid: same with `setup-m-uuid.sh` | random: exit 3, "kill did not reproduce"; uuid: exit 0, KILLED |
| n | fallthrough: suite 1's kill does not reproduce, suite 2's does | `MG_N_MARKER=$TMPDIR/mg-n-marker.$$ db/tests/mutation_gate.sh --setup-file $P/n-fallthrough/fixture/setup-n.sh --only-policy contact_segment.staff_only` (fresh marker path every time) | exit 0, killed.txt names `suite=steady_second` |

## The same-assertion comparison (decision)

Each confirmation rerun must fail with the same assertion line as the first run. Before comparing, UUIDs
(8-4-4-4-12 hex) are normalised to `<uuid>`, because a suite that seeds with `gen_random_uuid()` prints a
different id every run for what is the same assertion. Digits are NOT normalised: a count such as
`expected 0, got 1` is the behaviour under test, and a different number is a different observation, so the
kill stays unconfirmed (INFRA). Timestamps, random values and any other varying text are not normalised
either. Consequence: a suite whose failure text carries a non-uuid varying value can never kill a mutant and
shows up as INFRA, which is visible rather than silent; make such an assertion print stable text.

## Running all proofs and the "last run" record

`artifacts/mutation/proofs/run-all.sh [ids...]` (ids: a b c d e f f-rf g h i k k2 k3 m n l; an unknown id exits 64) runs the proofs above
with fresh temp dirs and marker files and checks, for each, the exit code, one key output line and, where the
claim is "this suite killed it" (b, c, k, k2, k3, m-uuid, n), that the newest run's `killed.txt` names that suite.
It writes `proofs/last-run.txt` (repo SHA, gate sha256 and its own sha256), regenerates the block below, and
replaces absolute local paths with `<repo>`, `<tmp>`, `<home>` in every file it wrote. A proof counts as run
only if it is listed there. `run-all-output.txt` is its console output plus the exit code.

Red records (what an older gate does with the new proofs): `proofs/red-records.sh` writes `m-varying-fail/red-main-gate-uuid.txt`
(main's gate has no UUID normalisation: INFRA, exit 3), and `k2-*/` and `k3-*/` `red-main-gate.txt` (main's gate already
has the function fix, so k2 and k3 pass there: not red) and `red-pre-fix-gate-f64f7e8.txt` (the gate before the fix: INFRA, exit 3, the
true red).

Last-run record: `proofs/last-run.txt` is written by `run-all.sh`; the block below is regenerated by it and names the ONE authoritative run directory per proof. Every other run directory was removed. Gate runs made by an earlier gate version are not kept; proof j is separate (see below).

<!-- authoritative-runs:begin -->
Generated by run-all.sh: repo `4d59dbf`, gate sha256 `8fae38da460d6c258319482545e6c41d0940efeec1c19d19f78cf760e8be1ab9`, run-all.sh sha256 `c7148586e224d6d3246d1062f3823c7e70cb6ea29323997bfd22dbada7542ca3`.

| proof | result | authoritative run |
|---|---|---|
| a | PASS | `a-broken-control/20261127T012449Z-4d59dbf` |
| b | PASS | `b-known-tested-policy/20261127T012455Z-4d59dbf` |
| c | PASS | `c-function-killed/20261127T012504Z-4d59dbf` |
| d | PASS | `d-infra-not-killed/20261127T012512Z-4d59dbf` |
| e | PASS | `e-suites-parse/20261127T012518Z-4d59dbf` |
| f | PASS | `f-filter-validation/output.txt` |
| f-rf | PASS | `f-filter-validation/require-full-output.txt` |
| g | PASS | `g-boom-not-killed/20261127T012520Z-4d59dbf` |
| h | PASS | `h-no-reproduce/20261127T012527Z-4d59dbf` |
| i | PASS | `i-non-public-schema/20261127T012534Z-4d59dbf` |
| k | PASS | `k-function-extra-setting/20261127T012536Z-4d59dbf` |
| k2 | PASS | `k2-function-no-search-path/20261127T012544Z-4d59dbf` |
| k3 | PASS | `k3-function-two-settings/20261127T012551Z-4d59dbf` |
| m-random | PASS | `m-varying-fail/random/20261127T012558Z-4d59dbf` |
| m-uuid | PASS | `m-varying-fail/uuid/20261127T012605Z-4d59dbf` |
| n | PASS | `n-fallthrough/20261127T012612Z-4d59dbf` |
| l-INT | PASS | `l-interrupt/output-INT.txt` |
| l-HUP | PASS | `l-interrupt/output-HUP.txt` |
<!-- authoritative-runs:end -->




Proof j (`j-coin-flip/`, statistics) is not part of `run-all.sh`; it is re-measured by `j-coin-flip/measure.sh` (see RESULTS.txt for the gate sha256 it ran at).

## What a full run returns on main today

A full, unfiltered run on main exits 1: it still has survivors (the supervisor's last full run, on main
with W7 and W1.1a, reported 8 survived and 0 inert; the exact list is each run's `survivors.txt`), so the
exit code stays 1 until that backlog is closed by new tests. Counts depend on which slices are merged. CI is meant to run the full gate with
`--require-full` (which exits 64 if anyone passes an `--only-*` filter, so a filtered run can never stand in
for the full one): `db/tests/mutation_gate.sh --require-full`. Until the backlog is closed that step is
expected to be red or to be configured as report-only; the workflow in `.github/workflows` does not call the
gate yet.

Known limit (also printed in every SUMMARY.md): database-level changes that a migration builds inside a
DO block, for example `revoke temporary on database` via `format(... current_database())`, are not seen by
the migration scan, so they are not re-applied to clones. The gate warns when a migration mentions
`current_database`.

`--require-full` (CI): `db/tests/mutation_gate.sh --require-full --only-policy tenant.tenant_staff_only`
exits 64. A filtered run prints `(filtered scope: N of M mutants)` on stdout and in its final line.

Stop the container afterwards: `docker stop mg-proof-pg`.
