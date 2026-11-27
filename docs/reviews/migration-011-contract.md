# Migration 011 contract: public_submit v2 and upload intent metadata

Owner: W2 (public intake). Defined by the supervisor on 27 Nov. Write it after W2.1 merges, and rebase it onto 010 when W1.1b merges.

## Scope
1. **Idempotency payload binding** (W2.1 item 12).
   - The submission stores a payload hash.
   - A reused key with a different hash or a different form raises, and the app maps that to 409 `idempotency_conflict`.
   - An identical replay returns the original reference.
   - The Q9 pin test flips.
2. **`form_version` into `public_submit`.** A stale version raises, and the app maps that to 409 `form_version_changed`.
3. **Upload metadata** (W2.2 request A):
   - add `upload_intent.filename text`;
   - add `upload_intent.checksum text check (checksum ~ '^[0-9a-f]{64}$')`;
   - new signature `issue_upload_intent(p_tenant uuid, p_declared_type text, p_max_bytes bigint, p_ip_hash text, p_filename text default null, p_sha256 text default null)`;
   - `public_submit` copies both into `submission_document`, with `filename = coalesce(intent.filename, storage_key)` and `checksum = coalesce(intent.checksum, '')`.
4. **`public_submit` returns `was_created boolean`** (request B), so the app can delete a replay's files at once.
5. **Stale intent sweep** (request C).
   - A definer function `list_unconsumed_upload_keys(p_tenant uuid, p_older_than interval)`, plus a matching delete.
   - An app-side hosted sweep runs hourly. It deletes a file only after its row is deleted.

## Rules
- Every definer function is owned by `portico_definer` and pins `search_path = pg_catalog, public, pg_temp`.
- EXECUTE goes to `portico_app` only, with `revoke … from public`.
  - The sweep's functions also go to `portico_app`.
  - Revisit this if W1.1b's least-privilege pin moves them.
- No policy changes: direct DML stays staff and business only.
- The migration is re-runnable, and has `db/rollback/011_down.sql` with a check script.
- A new suite is written red first on 001-010.
- The mutation gate shows 0 survived and 0 inert on everything 011 touches.
- The suite is registered in `setup.sh`, CI and `bin/status.sh`.
