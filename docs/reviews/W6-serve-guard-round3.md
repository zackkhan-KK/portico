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
