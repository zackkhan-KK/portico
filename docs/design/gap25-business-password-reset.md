# Gap 25: a business owner who forgot the password (design note, no code; for approval)

Base `w1.3-reset` at 2d5c0a9a. Already on this tree: `auth_token` (purpose `password_reset` is allowed; one open token per account and purpose), `token_issue` / `token_consume` (010; they handle `claim_invitation` and `email_verification` only), `session_revoke_all`, `AuthRateLimiter`, `IClaimMailer` with the file outbox, and the closed audit names `auth.password_reset_requested` / `auth.password_reset` (006 and `AuditWriter`). **Main has none of 010, the mailer or the limiter** (no `token_issue` anywhere in `db/` on main; 010 is the only definition, on w2.4-scanner): this builds after W1.1b/c land. The names are `auth.*`, not `account.*`: the closed list and its CHECK already use `auth.`, so I keep them.

## Recommendation: staff-assisted for the pilot, self-service after
- **Staff-assisted (pilot).** The owner phones or writes; an active `staff_admin` of the tenant opens the business and presses "Send a reset link". No anonymous endpoint, so nothing to enumerate and no mail-bombing; it is the claim invitation again (authenticated, throttled, audited). Reviewers cannot do it: a misused reset is an account takeover. If the address on file is wrong, staff change it first (the email-change trigger already retires open tokens). Staff never see the link or the token.
- **Self-service ("Forgot your password?") is the complement**, once a real mailer exists (gap 12: the file outbox does not reach an owner's inbox). It adds the enumeration, timing and mail-bomb surface, so it is its own review. Both share the table, token, completion function and audit names.

## The flow, in the owner's words
1. "I forgot my password": staff press `Send a reset link` (later: the owner types their email).
2. The owner gets an email: "Reset your password for {Tenant}. Use this link within 1 hour. If you did not ask, ignore this email; nothing changes."
3. The link opens `Choose a new password` (twice, 12 characters or more, as on the claim page). Done: "Your password is changed. You were signed out everywhere. Sign in with the new one."
4. An old, used or unknown link: "This link has expired or was already used", with how to ask for a new one.

## Token and database rules (migration 014)
- 32 random bytes, only inside the mail (never in a response, log, audit row or `after`); stored as SHA-256. **Single use, expires in 1 hour, bound to the account and tenant.** A new link retires the old one. Revoked on use, on any password change, on email change and on suspension.
- `token_issue` and `token_consume` gain the third purpose (CREATE OR REPLACE, otherwise the 010 bodies). New definer `reset_business_password(tenant, token_hash, new_hash)`, `portico_auth` only: consumes the token, requires an active verified account, sets `password_hash` / `password_changed_at`, clears failures and lock, **revokes every session of the account**, writes `auth.password_reset` (`after` = `{via, staff_id?}`, no token, no email). The application makes the Argon2id hash (as at claim); the function refuses any other format.
- Issuing writes `auth.password_reset_requested` (`after` = `{via, staff_id?, expires_at}`).

## No enumeration, rate limits
Self-service answers the same 202 and the same words whether or not the email has an account, in about the same time (login's dummy-hash pattern); mail goes out only if it has. Limits reuse `AuthRateLimiter` (new kinds, same 64 overflow shards): per IP (the `/api/auth` budget plus 5 requests an hour) and per address (3 an hour, silent: same 202, no mail); completion is limited per IP and the token is 256 bits. Staff-assisted: the `InvitationThrottle` pattern (one link per business per 10 minutes).

## W9 surfaces (new `docs/design/surface-password-reset.md`)
Staff, business detail: the `Send a reset link` control and its states (sent, no account yet: offer the claim invitation, no email on file, throttled, failed). Owner: `Choose a new password` and the link-no-longer-works state (claim page components). Sign-in: a line "Ask {Tenant} to send you a reset link" (later the form). The email itself (subject, plain-text body).

## What the migration touches (integration order)
`014_password_reset.sql` (next free number after 013; applies after 010, whose `token_issue` / `token_consume` it replaces: no other branch redefines them). New function `reset_business_password(uuid,text,text)`; `grant update (password_hash, password_changed_at) on business_account` to the definer if not already held; one more `portico_auth` pin in `990` (counts in `sessions_010` [E3] and `definer_008` [S1a]); `014_down.sql`, `990_before_014.sql`, rollback check, `setup.sh` and CI suite counts. No new table or column.
