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
| b | a tested policy is killed | `db/tests/mutation_gate.sh --only-policy business.business_access --only-policy submission.submission_select` | exit 0, both killed by `isolation` |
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
| o-* | grant classes E (execute), W (table write), R (role bypassrls), D (trigger drop); see the next section | `$P/run-all.sh o` | see the next section |

## Grant classes E, W, R, D (proofs o-*, fixtures in `o-grants/`)

Mutants are enumerated from the catalog, so they follow whatever migrations are present (on main today: 27, of which E 13, W 11, R 2, D 1; 79 on a tree with `990_role_grants.sql`). Label for `--only-grant` is the exact string in the SUMMARY (`inventory-grants.tsv` in a run directory lists them all):
E `<function signature> to <role or public>`, W `<insert|update|delete> on <table> to portico_app`, R `<role>`, D `<trigger> on <table>`.
Class R flips a cluster-wide role attribute, so the R mutants run alone, after the parallel phase, and the original attributes are restored after that phase and again in `cleanup()` (after the workers are killed).
Run these only against a throwaway cluster.

| proof | shows | wanted |
|---|---|---|
| o-exec-survivor | `grant execute on resolve_tenant(text) to public`: no real suite notices | exit 1, 1 survivor |
| o-exec-killed | same mutant with the fixture suite `grant_exec_proof_test.sql` registered | exit 0, killed by `grant_exec_proof` |
| o-trigger-survivor | `drop trigger business_touch on business` with `write_split_009` left out of the suite list (`o-grants/fixture/setup-o-trigger-before.sh`, the state before assertion V14 existed): no other suite notices | exit 1, 1 survivor |
| o-trigger-killed | same mutant on the real suites: `write_split_009` [V14] (write a business, wait, update it, `updated_at` must advance) kills it | exit 0, killed by `write_split_009` |
| o-table-killed | W: `update on audit_event`, `delete on business` granted to portico_app are caught by real suites | exit 0, killed by `security_003` and `write_split_009` |
| o-role-killed | R: `portico_app` and `portico_definer` gain BYPASSRLS, caught by real suites | exit 0, killed by `isolation` and `definer_008` |
| o-role-restored | after the R run no portico role has BYPASSRLS (`o-grants/roles-clean.sh`) | ROLES CLEAN |
| o-infra | a plain exception (no FAIL marker) that fires only on the grant mutant is INFRA | exit 3 |
| o-varying | a mutant-only FAIL whose text varies is INFRA (the coin-flip rule applies to grant mutants too) | exit 3, "kill did not reproduce" |
| o-interrupt-INT, o-interrupt-HUP | the gate is interrupted while portico_app has BYPASSRLS (observed true from a second session); afterwards exit 130 / 129, nothing left, all roles back to false (`o-grants/interrupt-r.sh`) | GRANT INTERRUPT PROOF: PASS |
| o-red-norestore | red record: the same gate with the restore line removed from `cleanup()` leaves `portico_app` bypassing RLS, so the interrupt proof FAILS (`o-grants/red-norestore.sh`) | RED RECORD: PASS |

Fixture suites are proof-only and unregistered in the real `setup.sh`; the survivors above are real gaps in the real suites (see `artifacts/mutation/grants-baseline/`).

## The same-assertion comparison (decision)

Each confirmation rerun must fail with the same assertion line as the first run. Before comparing, UUIDs
(8-4-4-4-12 hex) are normalised to `<uuid>`, because a suite that seeds with `gen_random_uuid()` prints a
different id every run for what is the same assertion. Digits are NOT normalised: a count such as
`expected 0, got 1` is the behaviour under test, and a different number is a different observation, so the
kill stays unconfirmed (INFRA). Timestamps, random values and any other varying text are not normalised
either. Consequence: a suite whose failure text carries a non-uuid varying value can never kill a mutant and
shows up as INFRA, which is visible rather than silent; make such an assertion print stable text.

## Running all proofs and the "last run" record

`artifacts/mutation/proofs/run-all.sh [ids...]` (ids: a b c d e f f-rf g h i k k2 k3 m n o l; an unknown id exits 64) runs the proofs above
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
Generated by run-all.sh: repo `def1fdd`, gate sha256 `416a193840c562ae00f7ba8c1977a126b6487af102afc687439f0401ba875a04`, run-all.sh sha256 `0e8ad5f43351a65cf03bf1010cd5bc03fba21f22947f64725e7ffce3fe8f2518`.

| proof | result | authoritative run |
|---|---|---|
| a | PASS | `a-broken-control/20261127T063357Z-def1fdd` |
| b | PASS | `b-known-tested-policy/20261127T063401Z-def1fdd` |
| c | PASS | `c-function-killed/20261127T063411Z-def1fdd` |
| d | PASS | `d-infra-not-killed/20261127T063419Z-def1fdd` |
| e | PASS | `e-suites-parse/20261127T063425Z-def1fdd` |
| f | PASS | `f-filter-validation/output.txt` |
| f-rf | PASS | `f-filter-validation/require-full-output.txt` |
| g | PASS | `g-boom-not-killed/20261127T063426Z-def1fdd` |
| h | PASS | `h-no-reproduce/20261127T063432Z-def1fdd` |
| i | PASS | `i-non-public-schema/20261127T063439Z-def1fdd` |
| k | PASS | `k-function-extra-setting/20261127T063441Z-def1fdd` |
| k2 | PASS | `k2-function-no-search-path/20261127T063449Z-def1fdd` |
| k3 | PASS | `k3-function-two-settings/20261127T063458Z-def1fdd` |
| m-random | PASS | `m-varying-fail/random/20261127T063507Z-def1fdd` |
| m-uuid | PASS | `m-varying-fail/uuid/20261127T063516Z-def1fdd` |
| n | PASS | `n-fallthrough/20261127T063524Z-def1fdd` |
| o-exec-survivor | PASS | `o-grants/exec-survivor/20261127T063536Z-def1fdd` |
| o-exec-killed | PASS | `o-grants/exec-killed/20261127T063545Z-def1fdd` |
| o-trigger-survivor | PASS | `o-grants/trigger-survivor/20261127T063555Z-def1fdd` |
| o-trigger-killed | PASS | `o-grants/trigger-killed/20261127T063603Z-def1fdd` |
| o-table-killed | PASS | `o-grants/w-killed/20261127T063613Z-def1fdd` |
| o-role-killed | PASS | `o-grants/r-killed/20261127T063624Z-def1fdd` |
| o-role-restored | PASS | `o-grants/r-killed/roles-after-r.txt` |
| o-infra | PASS | `o-grants/boom-infra/20261127T063636Z-def1fdd` |
| o-varying | PASS | `o-grants/varying-coinflip/20261127T063647Z-def1fdd` |
| o-interrupt-INT | PASS | `o-grants/output-interrupt-INT.txt` |
| o-interrupt-HUP | PASS | `o-grants/output-interrupt-HUP.txt` |
| o-red-norestore | PASS | `o-grants/output-red-norestore.txt` |
| l-INT | PASS | `l-interrupt/output-INT.txt` |
| l-HUP | PASS | `l-interrupt/output-HUP.txt` |
<!-- authoritative-runs:end -->










Proof j (`j-coin-flip/`, statistics) is not part of `run-all.sh`; it is re-measured by `j-coin-flip/measure.sh` (see RESULTS.txt for the gate sha256 it ran at).

## What a full run returns on main today

A full, unfiltered run on main exits 1: it still has survivors (with the grant classes, `artifacts/mutation/grants-baseline/` on
main at 18fec5b: 106 mutants, 89 killed, 17 survived, 0 inert, 82 s; the 6 older ones are the cut-list survivors, the 11 new ones are
EXECUTE to PUBLIC on 11 definer functions, expected to be killed by 990 + sessions_010 once W1.1b merges (the `business_touch` trigger drop is killed by `write_split_009` [V14]); the exact list is each run's `survivors.txt`), so the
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
