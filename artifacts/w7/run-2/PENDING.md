# W7 round 2: evidence PENDING Docker

Written while Docker Desktop was down. Nothing below has been run against this code. No pass is claimed.
An earlier red run of an earlier draft of `write_split_009_test.sql` against main was discarded: it
tested a different file (its fixture was knocked out by the first destructive probe, so several of its
reds were reds for the wrong reason).

| Evidence | Status | How to produce |
|---|---|---|
| `write_split_009` red on main (001-007, no 009), every red listed | pending Docker | `run-evidence.sh` step 1 |
| `write_split_009` green on main + 009 (expect 61 passes) | pending Docker | step 2 |
| `write_split_009` green on 008 + 009 (W1 `9684c6a`) | pending Docker | step 3 |
| `control_coverage` green on main + 009 and on 008 + 009 (expect 175 passes) | pending Docker | steps 4, 5 |
| `control_coverage` red on main without 009 | pending Docker | step 6 |
| split-policy neuters, each named by a failing assertion | pending Docker | step 7 |
| 009 idempotent (applied twice) | pending Docker | step 8 |
| gate, filtered to every 009 policy + `--only-table submission --only-table submission_document` | pending Docker | `db/tests/mutation_gate.sh` (v2, `--confirm-runs 3` default) |
| gate, full, survivors not above 10 | pending Docker | `db/tests/mutation_gate.sh` |
| `./setup.sh` | pending Docker | `./setup.sh` |
| `dotnet test` | pending Docker | `dotnet test` (the fixture applies every migration) |

Expected pass counts are derived by counting assertion sites, not observed:
`write_split_009` 61 (54 call sites, one of them a loop of 8), `control_coverage` 175
(165 + 4 for the W14 assertion now made on all six tables + 6 for the new W15).
If a run shows a different count, the registered number in `setup.sh`, CI and `bin/status.sh` is wrong and must be corrected.

Policies 009 creates (the gate filter): on `submission`: `submission_select`, `submission_insert`,
`submission_update`, `submission_delete`, `submission_insert_staff_only`, `submission_update_staff_only`,
`submission_delete_staff_only`; on `submission_document`: `submission_document_select`,
`submission_document_insert`, `submission_document_update`, `submission_document_insert_staff_only`,
`submission_document_update_staff_only`.
