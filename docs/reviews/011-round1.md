# Migration 011 round 1 (27 Nov, head 67ef055)

| Reviewer | Verdict |
| --- | --- |
| sme-security | REJECT |
| sme-database | REJECT |

Rebase onto W1.1b after it merges, under `docs/reviews/role-grants-contract.md`. Red first throughout.

## Blockers
1. **The scan verdict runs under its own role** (security HIGH; database finding 4).
   - Create `portico_scanner` (NOLOGIN in the migration; setup.sh grants LOGIN from `PORTICO_SCANNER_PASSWORD`; NOBYPASSRLS; no table privileges).
   - `set_document_scan_status`, a new `list_pending_documents(p_tenant)`, `list_tenant_ids`, and the sweep pair go to `portico_scanner` only, via 990.
   - The function checks `session_user` membership.
   - Flip F17 and F18 into negative tests: anonymous, staff and business each get 42501.
   - App: a hosted worker on `ConnectionStrings:Scanner`; the request path never holds it. DbRoleGuard pins it.
2. **Replay cleanup is intent-based only** (security HIGH, latent). Never delete files by key from the submit result.
   - A replay cleans up only through `delete_unconsumed_upload_keys(tenant, keys, …)`, which re-checks `consumed_at is null`.
   - Delete files only for the keys that call returns.
   - Test: a replay with identical keys leaves the original's files and rows intact.
3. **Born-clean documents** (security MEDIUM, from 009).
   - Revoke staff INSERT on `submission_document`; `public_submit` is the only writer.
   - Alternatively, a check plus trigger forcing `scan_status = 'pending'` on insert.
   - Test that a staff insert with `'clean'` is refused.
4. **Terminal states are enforced in the schema** (security MEDIUM). A `before update of scan_status` trigger raises unless old = `pending` and new ∈ {clean, infected, skipped}. Test that a direct `infected → clean` by the migration role raises.
5. **The 010 merge** (database HIGH 1-3).
   - The 990 contract.
   - DbRoleGuard and [E2] pin 011's signatures.
   - definer_008 S1a, S4c and S5 merged with 010's rows.
   - rollback_011 asserts "state before 011".
   - The rollback chain is 011_down, then 010_down, then 008_down.

## Same round
6. **The sweep uses `expires_at < now()`** in both the list and the delete, never `created_at` alone (security finding 4, database finding 6).
   - Add `upload_intent_sweep_idx (tenant_id, created_at) where consumed_at is null`, or index on `expires_at` per the new filter.
   - The worker loops until a batch comes back short (database 5, 12).
7. **A null payload hash on a stored non-null hash** raises `idempotency_conflict` (security 7).
8. **Audit and status:**
   - `left(p_status, 32)`;
   - rejected calls are audited only for scanner callers, now enforced by role (security 6, database 8);
   - document "caller commits, then raises";
   - add a `scan_failed` outcome for unreachable, timeout and size-exceeded (database 7).
9. **Intent locks in key order:** `order by` over `unnest(p_storage_keys)` (database 9).
10. **Constraints:**
    - `not valid` then `validate`;
    - `submission_document.checksum` check: `'' or ^[0-9a-f]{64}$` (database 10).
11. **Comments:** fix the comment at 011:12-15 (a replay after a form bump gives a conflict). Pre-011 rows with a null hash are accepted, and documented (database 11).
12. **Filename:** a test with a hostile `filename` (`../`, CRLF, control characters) shows it never reaches a path or a raw header (security 10).
13. **Contract item 7, the clamd client** (still to build). Fail-closed tests, red first:
    - unreachable;
    - timeout;
    - size-exceeded;
    - `FOUND`;
    - a second call on a terminal document.
    Each gets a security re-review when it lands.
14. **openapi:** JSON clients must use random keys of at least 128 bits. Per-IP rate limiting on `/api/public/submissions` comes with W1.1b's limiter.
