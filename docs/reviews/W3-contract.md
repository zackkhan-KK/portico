# W3 business portal contract (27 Nov): owner W4, flow 2

These are supervisor rulings on W4's contract request. Unverified against the proposal (owner ruling 7).

## Endpoints, business session only, RLS scoped
1. `GET /api/business/records/{id}`
   - 200 returns `{ id, legal_name, status, updated_at, fields: [{ key, label, value, editable }] }` plus an `ETag` (the xmin shortcut, with the W4.1 comment).
   - Labels come from the tenant's active form schema (`maps_to: "business.<column>"`).
   - A record the account does not own gives 404 `not_found`, identical to a nonexistent id.
2. `PATCH /api/business/records/{id}`
   - `If-Match` is required: 428 if missing, 412 if stale.
   - `Content-Type: application/json` is required, plus the same-origin write guard used on `/api/staff`.
   - Allow-list: `contact_name, contact_phone, website, dba, address_line1, address_line2, city, state, postal_code`.
   - **`contact_email` is NOT editable in this slice.** It burns open claim tokens through 010's trigger, and it is the binding address for `claim_business`. A later slice can add an email-change flow with verification.
   - Any other key gives 400 `unknown_field`. Values are validated server-side; an empty string clears an optional field.
   - 200 returns the new record and ETag.
   - It writes one `business.updated` audit row in the same transaction: actor business, `before` and `after` for the changed fields only. If the audit write fails, nothing is saved.
3. `GET /api/business/submissions`
   - Returns the account's submissions, newest first, with keyset paging.
   - Each item is `{ id, reference, status, form_key, submitted_at, decided_at }`, with no notes and no staff names.

## Tests required, red first
- A DB-level test: as a business session, an UPDATE of another account's business row affects 0 rows. RLS is proven, not assumed.
- Each protected field (status, source, account_id, tenant_id, legal_name, naics, business_type, contact_email) gives 400 with no change.
- Cross-account and cross-tenant GET, PATCH and list give 404 or an empty result. These use private tenants (R2).
- Audit row content. A rollback case: no audit row means no change.

## Also in W3.1 (W4)
- A staff page at `/staff/businesses/{id}` with "Send claim invitation", on W1.1c's `POST /api/staff/businesses/{id}/claim-invitations`. It uses the W4.2 console patterns. Until W1.1c lands, build the page and hide the button behind the surface check.
- Pages: `/account/sign-in`, `/account/claim?token=` (verify, then set a password, or sign in first on `sign_in_required`), `/account` (businesses from `/me`), the record view and edit, the submissions list, and sign-out. All use the shared shell, the four states, and the W4.2 live-region pattern.

## Mail in tests
W1.1c's mailer is an outbox. Flow 2's e2e reads the invitation through a test helper over the outbox (owner W6), not Mailpit. There is no extra container.

## Database
None. `portico_app` already has column-level UPDATE on `business` except `account_id`. The allow-list lives in the endpoint, and the DB test above proves RLS confines it.
