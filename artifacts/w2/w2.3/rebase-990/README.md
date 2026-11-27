# 011 on W1.1b's 990: the rebase plan (not for merge)

The draft is the branch `w2.3-011-on-990-draft`, head c202e1a (on 46f676c, the scratch merge of w1.1b 2be8f1d). All 10 suites pass on it with
`./setup.sh` (10/10, 20/20, 12/12, 7/7, 21/21, 105/105, 186/186, 187/187, 77/77, 151/151). Nothing is committed onto `w2.3-011`.

`011-on-990.db.adaptation.patch` is `git diff f71e262 c202e1a` for the files that differ between 011 as it stands (w2.3-011 f71e262) and 011 on 990:

| File | What changes |
| --- | --- |
| `db/migrations/011_submit_v2.sql` | creates `portico_scanner` (NOLOGIN, no table privilege); revokes EXECUTE from PUBLIC only (no grant to `portico_app`); `delete_own_unconsumed_upload_keys` (request path, only rows this transaction inserted, at most 20 keys); `set_document_scan_status` checks `session_user` is a member of `portico_scanner`; the scanner-only functions refuse a negative interval and more than 1000 keys (`22023`, `invalid_interval` / `too_many_keys`) |
| `db/migrations/990_role_grants.sql` | the pins: scanner executes `set_document_scan_status`, `list_pending_documents`, `list_tenant_ids`, `list_unconsumed_upload_keys`, `delete_unconsumed_upload_keys`, `known_storage_keys`; app executes `issue_upload_intent`, `public_submit`, `delete_own_unconsumed_upload_keys` |
| `db/tests/submit_v2_011_test.sql` | acts as the scanner with `SET SESSION AUTHORIZATION` (`SET ROLE` does not change `session_user`); [O1]-[O5] the amendment (151 passes) |
| `db/tests/definer_008_test.sql`, `db/tests/sessions_010_test.sql` | [S1a] names the thirty-one definer functions; sessions_010 [E2]/[E3] pin the LITERAL per-role lists (W1.1b's design), and the draft adds 011's functions to those literals |
| `db/rollback/011_down.sql`, `990_before_011.sql`, `990_down.sql`, `db/tests/rollback_011_check.sh` | chain 990_down -> 011_down -> 010_down -> 008_down; no hard-coded 13; 011_down restores the exact pre-011 definitions |
| `setup.sh` | 10 suites; counts |

To apply after W1.1b merges: rebase `w2.3-011` onto main, then `git apply -3 011-on-990.db.adaptation.patch`, and drop one workaround:
`db/rollback/990_before_011.sql` casts `roles` to text because 990's `roles := roles || 'portico_scanner'` fails when the role exists
(W1 is fixing this on w1.1b; drop the cast when the rebase picks up W1's fix).

## Amendment checks (docs/reviews/W2.2-round3.md item 1)

* the delete split: `delete_own_unconsumed_upload_keys` (app, cap 20) and `delete_unconsumed_upload_keys` (scanner, sweep) - [O3], [O5], and 011's grant to `portico_app` removed;
* `list_unconsumed_upload_keys` and `known_storage_keys` scanner-only (the [M10] pin test and `has_function_privilege` checks);
* a negative interval raises, arrays are capped at 1000 - [O1]-[O4], each killed by a mutant (`o-mutants.txt`: 6 of 6).

## Not built here (app side, blocked on the same merge)

`ScannerDataSource` / `ScannerDb` (a keyed data source on `ConnectionStrings:Scanner`, entering through `RequestDb` so the ArchitectureTests rule holds),
the `ScanWorker` hosted service (list tenants, `list_pending_documents`, scan, `set_document_scan_status`; the sweep and reconcile pass),
the `DbRoleGuard` scanner assertion, the endpoint change (download of a pending document answers 403 and signals the worker), and `PORTICO_SCANNER_PASSWORD` in
`setup.sh`/CI. The request path today still scans inline as `portico_app` (the contract's interim, W2.2 only merges after W1.1b + this rebase).

The helper scripts that produced the draft are in `scripts/`.
