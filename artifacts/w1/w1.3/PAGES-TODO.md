# W1.3b: the four pages, to build on the integrated tree (integration step 6)

`w1.3-reset` carries the backend only. `Pages/` is not on its lineage (it is on w3.2 and w4.x), and combining branches is the integrator's, so no page is built here.
Spec: `docs/design/surface-password-reset.md` on main (W9, 37d12fd9; `_ContactLine` at cde825e9). Every endpoint below exists and is tested on `w1.3-reset`
(`PasswordResetTests`, 31 tests; `password_reset_014_test.sql`, 50 assertions). Pages call them the way `Claim.cshtml.cs` calls the claim endpoints: through the
same code path as the JSON endpoint (a `BusinessPageAuth`-style service), never a second implementation of the rules.

Shared facts for all four:
- **Password policy** (one place, `BusinessAuthEndpoints.MinNewPasswordLength` = 12 and `MaxPasswordLength` = 1,024, both `public const`): the page uses the constants, it does
  not restate the numbers. The spec's "Use no more than 1,024 characters." is `MaxPasswordLength:N0`.
- **One dead-link answer:** every dead link is `410` code `reset_token_invalid` (unknown, malformed but present, expired, used, replaced, another tenant's, or the account changed
  since: address, password, suspended). The page must not try to say which. A body with no token at all is `400 validation_failed` (`fields.token`), which for the page is also the dead-link view.
- **No account email anywhere on the owner pages.** The endpoints return none (`verify` answers `{ "valid": true }`), so there is nothing to leak or to save against.
- **Error shape:** `{ error: { code, message, fields? } }`; `429` carries `Retry-After` (seconds) and, for the per-IP limiter, code `rate_limited`; for the staff cooldown, code `retry_later`.
- **Mailer words** come from `IClaimMailer.Delivery` where it exists on the integrated tree (`email` / `outbox` / unknown); on `w1.3-reset` there is no `Delivery` property, so the
  staff card's three wordings (A5) need it. The reset mail itself (spec D) is already built: `FileOutboxClaimMailer.SendAsync(PasswordResetMessage)`; the page work does not touch it.
- **Shared partial:** `@await Html.PartialAsync("_ContactLine", (string?)null)` for every contact line (dead-link page, sign-in line, throttle text). `SessionContext` already carries
  `TenantName`, `SupportEmail`, `SupportPhone` on this lineage; reconcile with `TenantView` at integration (one source for the tenant's name and contact).

## 1. Owner page: "Choose a new password" (`/account/reset?token=...`), spec section B
The route is the one the mail links to (`PublicUrls.ResetLink`: `https://{slug}.{domain}/account/reset?token=...`).

| Page action | Endpoint it calls | Contract |
| --- | --- | --- |
| GET renders the form, or the dead-link page | `POST /api/auth/business/password-reset/verify` `{ "token": "<from the query>" }` | `200 { "valid": true }` renders state 1. `410 reset_token_invalid` renders state 2 (the page answers `410`). `400` (no token) renders state 2. `429` renders state 3 with `Retry-After`. Consumes nothing (a mail scanner opening the link does not spend it). |
| POST submits the two passwords | `POST /api/auth/business/password-reset/complete` `{ "token", "password" }` | `204`: no session, no `Set-Cookie`; the page answers `303` to `/account/sign-in?reset=done`. `410`: state 2 (the link died during the post, state 7). `400 validation_failed` with `fields.password`: state 4, the summary item `New password: ...`. `429`: state 5. Any other status: state 6. |

Page-side only (the endpoint never sees it): the "two passwords differ" check (`Confirm new password: the two passwords are not the same...`) and the empty-confirm case. Check the
link first (call `verify`), then the differ/length items, then `complete`, as `Claim.cshtml.cs` orders its checks, so a dead link is never reported as a password problem.
The endpoint's own length messages are `Use at least 12 characters.` / `Use no more than 1,024 characters.` / `Enter a new password.`: map to the spec's labelled items.
Headers: `Cache-Control: no-store`, `Referrer-Policy: no-referrer` (the endpoints already send them; the PAGE must too). Acceptance 11 to 16 of the spec.

## 2. Staff card: "Password reset" on `/staff/businesses/{id}`, spec section A
| Page action | Endpoint | Contract |
| --- | --- | --- |
| At load: show the cooldown without a failed click | `GET /api/staff/businesses/{id}/password-resets` | `staff_admin` only (`403` otherwise, `401` signed out). `200 { "reset_last_sent_at": <ISO UTC> or null }`. `404 not_found` when the business has no account or is not in this tenant. State 8's two sentences come from this (10 minutes is the default `PasswordResets:PerBusinessCooldownSeconds` = 600). |
| "Send reset link" (after the confirmation panel) | `POST /api/staff/businesses/{id}/password-resets` (no body) | `202 { "expires_at": <ISO UTC> }` and nothing else (staff never see the link). `404 not_found`: ONE answer for no such business, another tenant's, no account yet, an account that is not active and verified (state 7). `403 forbidden`: a reviewer or viewer (state 9). `401`: session ended (state 12, redirect). `429 retry_later` with `Retry-After` seconds: the 10-minute cooldown (state 8). `500`: the mailer failed, nothing was stored (state 10, "nothing was sent" is true). |
| The address the confirmation names | the same `GET .../password-resets` | **Closed (gap A4):** the status read returns `{ "reset_last_sent_at", "address" }`. `address` is the account's SIGN-IN address (the one the mail goes to, never the contact address), admin only, from the same endpoint under the same 404 rule as the POST: no account, an account that is not active and verified, another tenant's business and an unknown id are ONE `404 not_found`, and no address is returned for them. The 202 still returns only `expires_at`. The card shows state 7 for the 404. |

Cards that exist per state (A1/A6): claimed business + administrator = the action; unclaimed + administrator = pointer to the claim invitation (state 2); claimed + reviewer/viewer = one line (state 3);
unclaimed + non-administrator = no card. The page decides this from the business record's `claimed` flag and the signed-in role; the endpoints enforce it regardless.
JS off: the floor is the existing "needs JavaScript" sentence (state 13); the server-rendered confirm page is optional.

## 3. Sign-in line swap, spec section C1 (business `/account/sign-in`)
No endpoint. Replace the interim words ("This site can't reset it yourself. Contact {Tenant}...") with `Forgot your password? Ask {Tenant.Name} to send you a reset link, then open the link in the email. {contact line}`
(`id="forgot-password"`; the failed-sign-in summary gets the second item linking to it, ONLY for the wrong-password failure: `invalid_credentials` from `POST /api/auth/business/login`, not `rate_limited`, not a 5xx).
Add a test that pins the new words (the coordinator's instruction); acceptance 17 and 18.

## 4. `?reset=done` notice, spec section C2 (`/account/sign-in?reset=done`)
No endpoint: the owner page's `303` lands here. Exactly the value `done` shows `<p id="form-notice" class="notice" tabindex="-1">Your password is changed. Every device that was signed in has been signed out. Sign in with your new password.</p>`
first in `main`; any other value shows nothing. It is static (a reload shows it again). The words are true because `reset_business_password` revokes every session of the account, this browser's included
(tested: `Every_session_of_the_account_ends_the_one_in_this_browser_included_and_nobody_elses_does`). Acceptance 19.

## Follow-ups recorded, not built (backend)
- **Retention sweep for `auth_token`.** Consumed and expired rows (reset, email-verification and staff-invitation tokens) are never deleted: they are SHA-256 hashes of one-time secrets and the
  trail of what was sent to whom. A retention policy (how long, and whether the audit rows are the trail instead) is an owner decision first; the status read's index
  (`auth_token_account_purpose_created_idx`) keeps that read cheap in the meantime. Not built on `w1.3-reset`.
- The reset's per-IP limit is the shared `/api/auth` per-IP limiter only; a per-account limit on `complete` is unnecessary (a link is 256 bits and dies on use) and is not built.

## Not in W1.3b
Self-service ("type your email") waits for a real mailer (gap 12) and its own review. A real mailer is required before real owners get reset links (README, "A forgotten business password").
