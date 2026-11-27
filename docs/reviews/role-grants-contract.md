# Role grants contract: one pinned list, applied last (27 Nov)

Problem: 010 pinned the per-role EXECUTE lists inside 010 and raised if a named function did not exist. 011 replaces two signatures and adds four functions. As written, a second apply of the chain aborts in 010, and the startup guard refuses to boot (sme-database, 011 review).

Decision (supervisor, integration owner):

1. **`db/migrations/990_role_grants.sql`** holds the ONLY per-role EXECUTE pinning.
   - `setup.sh` runs migrations in lexical order, so it always runs last, on every migrate.
   - It revokes EXECUTE on every `portico_definer`-owned function from PUBLIC, `portico_app`, `portico_auth` and `portico_scanner`.
   - It then grants exactly the listed signatures to each role.
   - It raises if a listed signature does not exist, because it is the newest file and must match the schema.
   - It is idempotent.
2. **010 keeps no grant loop.** Each migration still does `revoke … from public` on the functions it creates, so the gap between that migration and 990 is default-deny.
3. **Every later migration that adds or changes a definer function** edits 990's lists in the same commit.
4. **`DbRoleGuard`** and **`sessions_010_test.sql` [E2]/[E3]** read the same list.
   - Preferred: a single source, either parsed from 990 or a shared table generated from it.
   - Otherwise: a test that fails when the three disagree.
5. **The three roles' exclusive sets:**
   - `portico_auth`: session minting, claim tokens, login lockout, and account creation (W1.1b round-2 rulings).
   - `portico_scanner` (new in 011): `set_document_scan_status`, a new `list_pending_documents(p_tenant)` returning (id, storage_key, byte_size), `list_tenant_ids`, `list_unconsumed_upload_keys` and `delete_unconsumed_upload_keys`.
     - Only the scan and sweep worker holds this connection (`ConnectionStrings:Scanner`).
     - `set_document_scan_status` checks `session_user` membership of `portico_scanner`, which `set_config` cannot forge. The actor check is kept only as a tripwire.
   - `portico_app`: everything the request path calls, and nothing else.
   - **Amendment (27 Nov, sme-database on 011):** the request path must remove a refused or replayed request's OWN intents. Split the delete function:
     - `delete_own_unconsumed_upload_keys(p_tenant, p_keys)` goes to `portico_app`.
       - It deletes only the named keys.
       - It has no interval parameter and takes effect immediately.
       - The array is capped at 20.
     - `delete_unconsumed_upload_keys(p_tenant, p_keys, p_older_than)` (the sweep), `list_unconsumed_upload_keys` and `known_storage_keys` (reconcile) go to `portico_scanner` only.
       - `list_unconsumed_upload_keys` raises on a negative interval.
       - Arrays are capped at 1000.
6. **Rollback.** Each `NNN_down.sql` removes its own functions, and re-running 990 restores the previous lists.
   - The rollback checks assert "equals the state before NNN", not a hard-coded count.
   - `008_down` runs only after `010_down` and `011_down`.
7. **Mutation coverage.** W6's `w6/gate-grants` mutates 990's grants: each must be killed.

Sequence:
1. W1 adds 990 in W1.1b round 3. 010's loop moves there.
2. W1.1b merges.
3. W2 rebases 011, adds `portico_scanner` and its functions, and extends 990.

Unverified against the proposal (owner ruling 7).
