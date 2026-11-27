# W7 round 2: evidence PENDING Docker

Written while Docker Desktop was down. Nothing below has been run against this code. No pass is claimed.
An earlier red run of an earlier draft of `write_split_009_test.sql` against main was discarded: it
tested a different file (its fixture was knocked out by the first destructive probe, so several of its
reds were reds for the wrong reason).

| Evidence | Status | How to produce |
|---|---|---|
| `write_split_009` red on main (001-007, no 009), every red listed | pending Docker | `run-evidence.sh` step 1 |
| `write_split_009` green on main + 009 (expect 77 passes) | pending Docker | step 2 |
| `write_split_009` green on 008 + 009 (W1 `9684c6a`) | pending Docker | step 3 |
| `control_coverage` green on main + 009 and on 008 + 009 (expect 181 passes) | pending Docker | steps 4, 5 |
| `control_coverage` red on main without 009 | pending Docker | step 6 |
| split-policy and grant neuters, each named by a failing assertion | pending Docker | step 7 |
| 009 idempotent (applied twice) | pending Docker | step 8 |
| `rollback_009_check.sh` green on main and on 008, red against a no-op rollback | pending Docker | step 9 |
| gate, filtered to every 009 policy + `--only-table submission --only-table submission_document` | pending Docker | `db/tests/mutation_gate.sh` (v2, `--confirm-runs 3` default) |
| gate, full: this run is the NEW BASELINE (the policy inventory changed with 009), commit it | pending Docker | `db/tests/mutation_gate.sh` |
| `./setup.sh` | pending Docker | `./setup.sh` |
| `dotnet test` | pending Docker | `dotnet test` (the fixture applies every migration) |

Expected pass counts are derived by counting assertion sites, not observed:
`write_split_009` 77 (62 call sites, two of them loops of 8 and 9), `control_coverage` 181
(165 + 4 for the W14 assertion now made on all six tables + 6 for W15 + 6 for the W8b positive control).
If a run shows a different count, the registered number in `setup.sh`, CI and `bin/status.sh` is wrong and must be corrected.

Policies 009 creates (the gate filter, 8): on `submission`: `submission_select`, `submission_insert`,
`submission_update`, `submission_insert_staff_only`, `submission_update_staff_only`; on
`submission_document`: `submission_document_select`, `submission_document_insert`,
`submission_document_insert_staff_only`. There is no delete policy on either table and no
submission_document update policy, by design (the grants are revoked, nothing to govern; the
migration drops those names if a draft created them).

Mutants that rest on grants rather than policies (the gate does not mutate grants) are covered by the
`grant_*` neuters in step 7: `grant delete on submission`, `grant update on submission`,
`grant update (scan_status)` / `grant update` / `grant delete` on `submission_document`, `grant delete on business`.

Ruling applied: the `submission_document` DELETE policies and the re-grant section [E] were removed.
DELETE on that table is refused at the grant, and `write_split_009` asserts staff [C9], business [B9]
and anonymous [B17] each get "permission denied".

Wiring: `db/tests/rollback_009_check.sh` runs from `setup.sh` (after the suites, as `rollback_008`
does on W1's branch) and from its own CI step. It is not a SUITES entry, so it has no pass count.
