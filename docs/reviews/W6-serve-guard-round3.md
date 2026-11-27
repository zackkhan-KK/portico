# W6 serve-guard.2 (27 Nov, w6/serve-guard.2 37d543a, from main 1f61aa6)

| Reviewer | Verdict |
| --- | --- |
| sme-security | **APPROVE**, narrow. All 5 items from W6-serve-guard-round2.md are MET; no bypass of the connection-string check was found. |
| supervisor reproduction | trial e0fc901: served 1 and 2 clean back to back (181/119/0, flaky 0); gate 73/79 (0 inert) run under the guard; dotnet 612/612; harness 201/300/0 |

Proven:
- PGDATABASE and GATE_ADMIN_DB connection strings are refused (`=`, `postgres://`, `postgresql://`; `postgres:///` and a leading-space `host=` too). status.sh passes `-d postgres`.
- On a marked cluster holding an unexpected database, the drop-capable scripts refuse and serve-app warns.
- The freshness check covers user schemas, functions, extensions and roles.
- The README says the helper is the sanctioned path and the marker guards against mistakes, not people.
- The proof logs are normalised.

Process: committed with plain separate git commands. The proof runs needed the sandbox lifted (ipconfig and docker), which went through the permission gate.

## serve-guard.3 (W6, at the next touch of these scripts)
1. The allow-list admits `portico` and `portico_*`, which setup.sh drops. Either say in the README that they are disposable, or have the rig comment every database it creates (`portico:e2e-throwaway`) and refuse to drop an existing one without the comment. Tighten `mg_` and `guard_` to the real names.
2. `db/tests/rollback_008_check.sh` and `rollback_009_check.sh` take `-d "$DBN"` from argv with no guard. Source the guard there too.
3. Re-check for unexpected databases inside setup.sh's `recreate()`, immediately before each drop.
4. status.sh prints the guard's actual reason in its SKIPPED line.
5. Optional: the freshness check also counts user types, event triggers and template1 contents.

## serve-guard.3 round 1 (27 Nov, w6/serve-guard.3 897a9f91): security **REJECT narrow**
- **Proven:**
  - Only two executable drop paths remain (`throwaway-guard.sh:106`, `mutation_gate.sh:106`), and both are gated.
  - Names are validated before any guarded SQL.
  - The gate's "own prefix" rule cannot drop what the run did not create.
  - The red is stamped d78aa954 and the green 9df8c619.
- **Blocking:**
  1. **CI breaks (high, functional).** `.github/workflows/portico-tests.yml:145-150` creates `portico_t_rollback_008` and `_009` with a raw `create database`, so they carry no comment, and the rollback checks now exit 2. Create them through `throwaway_create_database` (or comment them), then prove it with a CI-shaped run.
  2. **The existence probe fails open** (`throwaway-guard.sh:101-106`, medium). If the existence query's connection fails, the comment check is skipped and the drop runs. Use ONE query that returns existence and comment together, and refuse on any failure or unexpected output.

## serve-guard.3.1 (W6, after deploy-1.3): items 1-2 above, plus
3. Narrow the check-to-drop window with one conditional drop in a single psql session (`\gexec`), or state the window in the header.
4. `drop_db` in the gate prints to stderr when it refuses; optionally re-check for unexpected databases in `sweep`.
5. Treat a name-matching database without a rig or e2e comment as unexpected, or reword the README and header; CI's raw `create database portico` then needs a comment too.
6. State the comment layer's model in the header and README: it guards against mistakes, not people, because the database owner can set the comment.
7. Name validation in the gate's `drop_db` and `clone_db`.
8. A "do not run" header on the archived `artifacts/mutation/proofs/*/fixture/setup-*.sh`.
9. Count user types in `template1` too.
