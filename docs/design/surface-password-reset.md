# Surface spec: business password reset, staff-assisted (PILOT-READINESS gap 25)

W9, 27 Nov. Status: ready for dispatch. It is a **pilot gate, not a demo gate**: the demo surfaces keep priority, and W5 (cross-staffed as
W1.3, branch `w1.3-reset`) is already building to the claim-invitation pattern and adjusts to this when it lands. Nothing here blocks it.

Source of the rules: `docs/design/gap25-business-password-reset.md` at `w1.3-reset` 017c10d, approved by the supervisor
(`docs/coordination/supervisor-to-w9-password-reset-surface.md`): a `staff_admin` presses "Send a reset link" on the business page;
reviewers cannot; staff never see the link or the token; the link works once and expires in **1 hour**; staff can send at most **one per
business per 10 minutes**; self-service ("type your email") waits for a real mailer (gap 12) and is **not** in this spec.

Four surfaces, one handshake, the same shape as the claim invitation (staff makes a one-time link, the owner uses it once):

| # | Surface | Where | Who |
| --- | --- | --- | --- |
| A | "Password reset" card on the business page | `/staff/businesses/{id}` | Administrator (others see one line) |
| B | "Choose a new password" | `/account/reset?token=...` (route name is W5's; this spec calls it that) | The business owner, from the email |
| C | A line on the business sign-in page, and a success notice on it | `/account/sign-in` | The owner who forgot |
| D | The email | an outbox file now, a real mailer later | The owner |

Flow: F2, the returning-owner branch. Nothing here changes flows 3 or 4. Staff password reset (the staff console's own sign-in) is not covered.

## 0. Things outside W9's call (best reading used; none blocks)

| # | Question, for W5 | Best reading used |
| --- | --- | --- |
| Q1 | Which address does the mail go to: the **account's** sign-in email or the business's contact email? They can differ if the record's email was edited. The confirmation must name the address the mail will really use. | The server returns the address the link goes to; the page prints that one, labelled "the address this account signs in with". The page never prints the contact email there. |
| Q2 | Can the business status (or a GET) say **when the last reset link was made**, so the page can show the throttled state at load without a failed click? | Yes: `reset_last_sent_at`. Without it the page shows the shorter throttled sentence (section A, state 8) and only after a click. |
| Q3 | The refusals. | `202` made (body: `expires_at` only); `429` with `Retry-After` (throttle); `403` role; `401` session; one `404` for every "cannot": no such business, no account yet, no contact email, account not active, other tenant. The page words it once. |
| Q4 | Maximum password length (the claim page spec asks the same). | 1,024 characters; message `Use no more than 1,024 characters.` |
| Q5 | Does a successful reset sign out **this** browser too? | Yes. It revokes every session of the account, so the page says so. |
| Q6 | **Not a design call, for the supervisor.** With the file outbox, whoever looks after the outbox can read a reset link, which is the owner's account. For the claim link that is a nuisance; for a reset it is an account takeover by anyone with outbox access. Gap 12 (a real mailer) should gate **real** use of this feature, not only its demo. | The staff wording is true for each mailer (section A) and says so plainly; nothing here hides it. |

---

## A. Staff: the "Password reset" card on `/staff/businesses/{id}`

### A1. Job, entry point

An administrator gives an owner who has forgotten their password a way back in, after the owner has phoned or written. The page is already
reached from the queue: rail **Applications**, an application, the link **Business record** (W3.2 round 1 item 7). There is no new entry
point and none is needed. The card sits **after** the "Claim invitation" card and uses the same `.card` markup, so the two read as a pair. Exactly
one of the two cards offers an action for a given business:

| Business | "Claim invitation" card | "Password reset" card |
| --- | --- | --- |
| Not yet claimed (no account) | Offers the invitation (unchanged) | Administrator: a pointer to the invitation (state 2). Others: **no card** |
| Claimed (has an account) | Says it is already claimed (unchanged) | Administrator: the action. Others: one line (state 3) |

### A2. Layout

`section.card[aria-labelledby="reset-heading"]`, `h2#reset-heading` **Password reset**, then (in this order):

1. A polite live region `p#reset-status.notice[role=status][aria-atomic=true]`, present and empty from first paint, and `#reset-alert` slot (same arrangement as `#invite-status` and `#invite-alert`, so the same script shape works). **Request R-P2**: an empty `.notice` draws an empty bar (`inventory-observed.md`, `.notice:empty`); until that lands the builder does not add a stylesheet for it.
2. One explanation paragraph (state-specific, below).
3. The button, or the confirmation panel.

### A3. The button

Label: **Send a reset link**. A `button`, never an icon, never "Reset". `type="button"` (it opens the confirmation; it sends nothing). Same
busy rule as the invitation: after a click that sends, `aria-disabled="true"`, never `disabled`.

### A4. The confirmation (required: names the address)

Pressing **Send a reset link** reveals a panel in place, directly under the button, which is hidden while the panel is open (so there is one control
on screen, not two):

```html
<div id="reset-confirm" role="group" aria-labelledby="reset-confirm-title" tabindex="-1">
  <h3 id="reset-confirm-title">Send a reset link to {address}?</h3>
  <p>{address} is the address this account signs in with. The link goes there and nowhere else. It works once and for 1 hour. The owner's current password keeps working until they choose a new one. You will not see the link. This is recorded in the activity log.</p>
  <p>Check that this is the owner's current address before you send.</p>
  <div class="actions">
    <button type="button" class="button" id="reset-send">Send reset link</button>
    <button type="button" class="button button--quiet" id="reset-cancel">Cancel</button>
  </div>
</div>
```

- The panel is `role="group"`, not a dialog: nothing behind it is made inert, and nothing is trapped.
- **Focus:** opening moves focus to the panel (`tabindex="-1"`, so the title is read). **Cancel** (and Escape) closes it and returns focus to **Send a reset link**. **Send reset link** keeps focus where it is (it becomes `aria-disabled`).
- The two buttons carry **different words**, so the difference never depends on colour. Note: `.button--quiet` and `.button--secondary` currently render as primary because of rule order in `portico.css` (`inventory-observed.md` 3.1, request R1 on `frontend-architect`). Until R1 lands, Cancel looks like Send. The words are the safeguard and are not to be shortened.
- `{address}` is in `<strong>`. Long addresses wrap (the `p` rule applies).

### A5. Words that are true for the mailer registered (`data-delivery`)

The same discipline as the claim card: "emailed" appears only for a mailer that sends email.

**Explanation paragraph (state 1, above the button):**

| Delivery | Words |
| --- | --- |
| `email` | `The owner has an account and has forgotten their password. This emails them a one-time link to choose a new one. The link works for 1 hour. Only an administrator can send it.` |
| `outbox` | `The owner has an account and has forgotten their password. This makes a one-time link to choose a new password, valid for 1 hour. This system does not send email yet: the link is saved to the outbox, and whoever looks after the outbox passes it on. Anyone who can read the outbox can read the link, so only pass it on to the owner. Only an administrator can send it.` |
| unknown | `The owner has an account and has forgotten their password. This makes a one-time link to choose a new password, valid for 1 hour, and hands it to the mailer. How it reaches them depends on the mailer.` |

**Confirmation of success** (goes in `#reset-status`; `{until}` is a local date, time and zone, as in the claim card):

| Delivery | Words |
| --- | --- |
| `email` | `Reset link emailed to {address}. It works once and expires {until}. A new link can be sent in about 10 minutes, and replaces this one.` |
| `outbox` | `The reset link for {address} is ready in the outbox. It has not been emailed: whoever looks after the outbox passes it on. It works once and expires {until}. A new link can be sent in about 10 minutes, and replaces this one.` |
| unknown | `The reset link for {address} was handed to the mailer, and we cannot confirm it was delivered. Ask the owner to check their inbox and spam folder. It expires {until}. A new link can be sent in about 10 minutes, and replaces this one.` |

The words `Reset link sent` appear nowhere; the strings `ready in the outbox` and `has not been emailed` match the claim card so the e2e
helpers can share an assertion.

### A6. Every state of the card

| # | State | When | The card shows |
| --- | --- | --- | --- |
| 1 | **Ready** | Administrator; business has an account and an address | A5 paragraph, button **Send a reset link** |
| 2 | **No account yet** | Administrator; business unclaimed | `This business has no account yet, so there is no password to reset. To give the owner access, send a claim invitation instead.` plus the link **Go to Claim invitation** (`href="#invite-heading"`). No button |
| 3 | **Not an administrator** | Reviewer or viewer, claimed business | `Only an administrator can send a reset link. If the owner has forgotten their password, ask an administrator.` No button |
| 4 | **Confirming** | After the button | The A4 panel; the button is hidden |
| 5 | **Sending** | After **Send reset link** | Status `Making the reset link…`; **Send reset link** is `aria-disabled`, label unchanged; a second activation does nothing; Cancel is inert |
| 6 | **Done** | `202` | Panel closes; status is the A5 confirmation; **Send a reset link** returns, `aria-disabled` for 10 minutes (the throttle), then re-enabled; focus goes to the button |
| 7 | **No address / cannot send** | `404`, or known at load | `A reset link cannot be sent for this record. It may have no account, no contact email, or an account that is not active. Nothing was sent.` Error summary on a failed click; a plain paragraph in place of the button when known at load (no contact email: `There is no contact email on record, so there is nowhere to send a link.`) |
| 8 | **Throttled** | `429` with `Retry-After`, or `reset_last_sent_at` within 10 minutes at load | With the timestamp: `A link was sent {n} minutes ago. You can send another in {m} minutes. The link already sent still works until it expires.` Without: `A link was sent to this address recently. You can send another in about {m} minutes. The link already sent still works until it expires.` `{m}` whole minutes rounded up, at least 1; `1 minute`, `less than a minute` under 60 s; `{n}` whole minutes rounded down, `less than a minute` under 60 s. The button is `aria-disabled` and described by this text (`aria-describedby`). On a failed click it is the error summary (A7); at load it is a paragraph |
| 9 | **Role refused** | `403` | `Your role cannot send reset links. Only an administrator can. Nothing was sent.` |
| 10 | **Server error** | `5xx`, including a mailer that failed | `We could not make the reset link. Nothing was sent. Try again in a moment.` (the request rolls back on a mailer failure, so "nothing was sent" is true) |
| 11 | **No network** | fetch rejects | `We could not reach the server, so we cannot tell whether a link was made. Check your connection. Before you try again, look in the outbox or ask the owner whether a link arrived: a new link replaces the last one.` (for `email`: `...ask the owner whether an email arrived...`) |
| 12 | **Session ended** | `401` | Redirect to `/staff/sign-in?next=...&reason=ended` (existing behaviour) |
| 13 | **JS off** | | **Required floor:** in place of the button, `Sending a reset link needs JavaScript, and it is not running. Turn it on in your browser, then reload this page.` (existing claim-card words), no dead button. **Target, if W5 has capacity:** **Send a reset link** is a link `a.button` to `/staff/businesses/{id}/reset`, a server-rendered page whose body is the A4 panel in a `form method="post"` with antiforgery and `Cancel` as a link back; the result is a 303 to the business page with the A5 text in a focused `.notice` (`id="form-notice"`, `tabindex="-1"`, as the portal does). For a security action the target is the better design; the floor is the least rework |

### A7. Errors use the product's one error shape

Failures (states 7 to 11) render `div#reset-alert-summary.error-summary[role=group][tabindex=-1][aria-labelledby]` with `h2` and `p`, and move
focus to it, as in `surface-business-followups.md` section 3 (`There is a problem` is for form errors; a refusal of an action takes a title that
says what did not happen): title `No reset link was sent` for 7, 8, 9, 10; `We cannot tell whether a link was made` for 11. The summary is removed when the next action starts. No status code, no `Retry-After`, no `token` or `JSON` appears.

### A8. Keyboard and screen reader (card)

Tab: command bar **Sign out**, rail, then main: back link, **Send a reset link** (and, below it, the claim card's button when that card offers one).
After **Send a reset link**: focus to the panel title ("Send a reset link to {address}?", then its text, read once). Tab: **Send reset link**, **Cancel**.
After **Send reset link**: focus stays; status says `Making the reset link…`; then the A5 confirmation, once; **no focus move**. On failure:
focus moves to the summary and its title is read first. After **Cancel**: focus returns to **Send a reset link**; nothing is announced.
The status paragraph is outside the panel and outside any `aria-busy` region, so it is announced when the panel closes.

---

## B. Owner: "Choose a new password" (`/account/reset?token=...`)

### B1. Job, entry point

An owner who has forgotten their password chooses a new one, once, from a link in a message, and is told what happened. The only entry point is the
link in the email; there is no navigation to it, and a person typing the address by hand gets the dead-link state. The page is public chrome
(no sign-in needed) and works with scripting off. Like the claim page it sets `Cache-Control: no-store` and `Referrer-Policy: no-referrer`
(the link is a credential), and **a GET consumes nothing** (a mail scanner that opens the link does not spend it).

### B2. States

| # | State | When | Title and h1 | Body and the one primary action |
| --- | --- | --- | --- | --- |
| 1 | **Valid link** | Token valid | `Choose a new password` (both) | Lede: `Choose a new password for your {Tenant.Name} business account. This link works once, and for 1 hour from when it was sent.` Form below. **Primary: `Change password`** (busy: `Changing your password…`) |
| 2 | **Link no longer works** (`410`) | Unknown, expired, used, replaced by a newer link, or no token. One answer: it does not say which | Title `This link is no longer valid`; h1 `This reset link has expired or has already been used` | `A reset link works once, and only for 1 hour. To get a new one, ask {Tenant.Name} to send you another.` then the contact line (R-F1). Then `Changed your password a moment ago? <a>Sign in</a>.` **Primary: the contact line** (there is no button). Names nothing about the account |
| 3 | **Busy** (`429` on GET) | Too many attempts from this connection | `Try again in a moment` (both) | `There have been too many attempts from this connection. Wait about {wait}, then open your link again.` No action; `Retry-After` set |
| 4 | **Problem with the password** | A post that fails validation | Title `Error: Choose a new password`; h1 unchanged | Error summary first (B3), the form below, both boxes empty |
| 5 | **Post throttled** (`429` on POST) | | as 4 | One item: `Too many attempts. Wait about {wait}, then try again.` Link and form unchanged |
| 6 | **Post failed** | Any other refusal on a still-valid link | as 4 | One item: `Your password was not changed. Nothing was changed. Try again.` |
| 7 | **Link died during the post** | The link was used or expired between GET and POST | State 2 | The server answers as state 2 (the same single answer) |
| 8 | **Success** | Password changed | 303 to the sign-in page, with the success notice (section C) | The reset page is never re-rendered after success. Back and reload show state 2 |
| 9 | **Too large** | Post over the 16 KB limit | existing page | Unchanged from the portal; the message must not mention files (portal spec) |
| 10 | **JS off** | | | Everything above works. Script only focuses the summary, makes summary links focus their field, and blocks a double submit. Without it a double submit may send two posts: the second finds the link spent and renders state 2, which is why state 2 offers **Sign in** |

### B3. The form and the errors

```
New password          hint: At least 12 characters. Use a password you do not use anywhere else.
Confirm new password
[Change password]
```

| Element | Spec |
| --- | --- |
| Labels | `New password`, `Confirm new password` |
| Fields | `type="password"`, `autocomplete="new-password"` on both, `required`, `aria-required`, no `maxlength` (the server decides; paste is welcome), `aria-describedby` the hint and, when invalid, the error. A visible hint, not a placeholder |
| Show password | Not offered (it needs script). Not required |
| Username field | None. The page never prints or embeds the account's email address (the link holder is not yet proven), so a password manager is not given a username to save against |

Errors: `div#error-summary.error-summary[role=group][tabindex=-1]` first in `main`, before the `h1`, `h2` `There is a problem`, a `ul` where each item names the field's label and links to it:

| Case | List item |
| --- | --- |
| Under 12 characters | `New password: use at least 12 characters.` -> `#password` |
| Over 1,024 characters | `New password: use no more than 1,024 characters.` -> `#password` |
| Differ | `Confirm new password: the two passwords are not the same. Type the new password again in both boxes.` -> `#password-confirm` |
| Both | Both items |
| Empty | `New password: enter a new password.` / `Confirm new password: enter the new password again.` |

Each field also shows `.field-error` with the `Error: ` prefix for screen readers (as in `_Field`), `aria-invalid="true"`, `.field--error`. Both boxes come back empty. The title is prefixed `Error: `.

### B4. Words the owner never sees

`token`, `claim`, `reset_*`, a status code, `Retry-After`, `session`, `revoked`, `outbox`, `mailer`. The word is **link**. It never says whether an account exists for any address.

### B5. Keyboard and screen reader (owner page)

Tab: skip link, [summary links on an error], New password, Confirm new password, Change password, footer contact links. On arrival nothing is focused
(title and `h1` read). After a failed post: focus on the summary (script) or the summary as the first content (no script); title `Error: ...`; a
summary link focuses its field, which reads its label, hint and error. After **Change password**: the button is `aria-disabled` and its label becomes
`Changing your password…`; the next page's title is the announcement. No live region on this page: every change is a page load.

---

## C. Business sign-in (`/account/sign-in`): the line, and the success notice

### C1. The forgotten-password line

Always visible, directly under the **Sign in** button (not only after a failure; a person who has forgotten does not need to fail first):

`Forgot your password? Ask {Tenant.Name} to send you a reset link, then open the link in the email. {contact line}`

The contact line is the shared partial (`_ContactLine`, request R-F1 in `surface-business-followups.md`): the tenant's `support_email` and `support_phone`, or `Contact {Tenant.Name} directly.` when neither is set. This replaces the interim line in that spec: it now tells the owner what to ask for, because the thing exists. It promises one thing only: that staff can send a link. It does not promise a time.

An `id="forgot-password"` on the paragraph, and in the failed-sign-in summary (`That email address and password do not match. Check them and try again.`) a second list item `Forgot your password? <a href="#forgot-password">Find out how to get a reset link.</a>` linking to it. Only on the wrong-password failure, not on rate-limit or server errors.

### C2. The success notice

After a successful reset the owner lands here: `/account/sign-in?reset=done` (a fixed word; it carries no secret and no identity).
First in `main`, before the `h1`: `<p id="form-notice" class="notice" tabindex="-1">Your password is changed. Every device that was signed in has been signed out. Sign in with your new password.</p>`
`portico.js` already moves focus to `#form-notice`; without script it is the first content. The email field is empty and focused only by
Tab. If `reset` is any other value, no notice. Reloading shows it again (it is static); that is acceptable and is not a security state.

### C3. States

| State | Behaviour |
| --- | --- |
| Normal | h1, lede, form, the line, contact details |
| After a wrong password | Summary (with the extra item), line, `Error: ` title (as `surface-business-followups.md` section 3) |
| After a reset | The C2 notice above the `h1` |
| Both a notice and an error | Cannot happen: the notice is only on a GET |
| JS off | Server-rendered; works |
| Tenant has no contact set | `Forgot your password? Ask {Tenant.Name} to send you a reset link, then open the link in the email. Contact {Tenant.Name} directly.` |

---

## D. The email

Plain text, one link, no HTML part, no images, no tracking. Subject is distinct from the claim email's so a reader, and a test that picks the
newest message to an address, can tell them apart.

**Subject:** `Reset your password for {Tenant.Name}`

**Body:**

```
Hello,

{Tenant.Name} sent this message because a password reset was requested for your business account.

Use this link to choose a new password:

{link}

The link works once and expires in 1 hour, at {2:05 PM UTC on Nov 28, 2026}. After you choose a new password, you will be signed out on every device and asked to sign in again.

If you did not ask for this, you can ignore this email. Your password stays the same unless you open the link and choose a new one.

Do not forward this email. Anyone who has the link can choose a new password for your account.

Questions? {Email support_email. Call support_phone.}
{Tenant.Name}
```

Rules:
- Who sent it: `{Tenant.Name}` in the first line, in the signature and as the `From` name. No staff member is named.
- The expiry is stated as a clock time in UTC **and** as `1 hour`, so a message read late is not a surprise. (A tenant time zone would be better; none exists.)
- The contact line is built from `support_email` and `support_phone`; a missing one is omitted; with neither, the line and the `Questions?` lead-in are dropped (no invented contact).
- The link is the only link. The business name, the staff member's name and the owner's email address do not appear (an inbox is not private from everyone who forwards or screenshots it).
- A real mailer must not change these words, so the demo shows what production sends.
- Needs data the claim message already needs: `TenantName`, `SupportEmail`, `SupportPhone`, `ExpiresAt`, `To`, `Link`. W5 owns the message type.

---

## E. Components, and requests

**Used from `main`:** `.card`, `.notice`, `.error-summary`, `.field`, `.field--error`, `.field-error`, `.hint`, `.button`, `.button--quiet`, `.actions`, `.stack`, `.lede`, `.visually-hidden`, and the shell's public and console chrome. `.card` and `dl.facts` arrive with the w3.2 merge. No new stylesheet and no new class.

| # | Request to `frontend-architect` | Why |
| --- | --- | --- |
| R1 (exists, `inventory-observed.md`) | Move `.button--secondary`, `.button--quiet` and the disabled rule after `.button:hover` | Cancel and Send otherwise look the same, and a busy `Send reset link` under the pointer goes grey on navy at 2.15:1 |
| R-F1 (`surface-business-followups.md`) | `_ContactLine` partial | Used by the dead-link state, the sign-in line, the throttle text and the email's contact line |
| R-P1 | An in-place confirmation pattern: a `role="group"` panel in a `.card`, hiding its trigger, with named focus rules | Only this surface needs it today; it is specified in A4 and built inline. If a second use appears it becomes a partial |
| R-P2 | `.notice:empty` collapses (exists in `inventory-observed.md`, R2) | An empty live region should not draw an empty bar |

These are shell changes, so they carry ruling 14.8's gate (the served e2e suite green, and `sme-accessibility` on focus). None blocks the words.

## F. Acceptance checks a test can assert

**A. Staff card**
1. As `staff_admin` on a claimed business: a button named `Send a reset link` exists; it is the only action in the "Password reset" card. As `staff_reviewer` and `staff_viewer`: no such button, and the text `Only an administrator can send a reset link` is present.
2. As `staff_admin` on an unclaimed business: no `Send a reset link` button, the text `has no account yet` and a link `Go to Claim invitation`. As a reviewer on an unclaimed business: no "Password reset" card at all.
3. Click `Send a reset link`: a `group` named `Send a reset link to {address}?` appears and holds focus; it contains the address in `<strong>`; the trigger button is hidden; no request has been made.
4. `Cancel` and `Escape` close the panel and return focus to `Send a reset link`; no request is made.
5. `Send reset link` (double click): one `POST`; the button is `aria-disabled`, not `disabled`; `document.activeElement` does not move.
6. With the file outbox the `status` region contains `ready in the outbox` and `has not been emailed` and does not contain `emailed to`, `Reset link sent` or `Reset link emailed`. With an `Email` mailer it contains `Reset link emailed to {address}`. With an unknown mailer it contains `cannot confirm it was delivered`.
7. The outbox message for that address exists, its subject is `Reset your password for {Tenant.Name}`, and **neither the page, the response body, nor the audit rows contain the token**.
8. A second click inside 10 minutes (mocked `429`, `Retry-After: 360`) shows `in about 6 minutes` and `The link already sent still works`; a mocked `Retry-After: 30` shows `less than a minute`; no digit string `429` appears. With `reset_last_sent_at` four minutes ago at load: `A link was sent 4 minutes ago. You can send another in 6 minutes.` and the button is `aria-disabled`.
9. Mocked `403`, `404`, `500` and a network failure each focus an element with `role="group"` whose heading is `No reset link was sent` (or `We cannot tell whether a link was made`); none renders `{"error"`, a status code, `token` or `Retry-After`.
10. With scripting off the card contains `needs JavaScript` and no focusable `Send a reset link` control (floor), or a working server-rendered confirm page (target). axe clean in every state.

**B. Owner page**
11. A `GET` of a valid link twice renders the form both times. The page has `Cache-Control: no-store` and `Referrer-Policy: no-referrer`, and does not contain the account's email address.
12. A used, expired, replaced, malformed and missing link render the **same** page: title `This link is no longer valid`, with a `Sign in` link, the tenant's contact line, and no field or name. The status is `410`.
13. A password of 5 characters (script off): summary first with `Error: ` in the title, one item that starts `New password:` and links to `#password`, both boxes empty.
14. Different passwords: the item starts `Confirm new password:` and links to `#password-confirm`.
15. A valid post answers 303 to `/account/sign-in?reset=done`; a reload of the reset link then shows the dead-link page; the old password no longer signs in; the new password does; any other session of that account is signed out (a replayed old session cookie gets the sign-in redirect).
16. No page text contains `token`, `claim`, `outbox`, `mailer`, `Retry-After` or a status code.

**C. Sign in**
17. `/account/sign-in` always contains `Forgot your password? Ask {Tenant.Name} to send you a reset link`, with a `mailto:` link to the tenant's `support_email` when set.
18. A failed sign-in with a wrong password adds a summary item linking to `#forgot-password`; a rate-limited failure does not.
19. `/account/sign-in?reset=done` shows `Your password is changed` in `#form-notice`, first in `main`, focused with script on; `?reset=anything-else` shows no notice.

**D. Email**
20. The outbox `text` contains the tenant's display name, one link, `expires in 1 hour`, `If you did not ask for this`, `Do not forward this email`; it does not contain the business's name, the owner's email address, `the City` (unless that is the tenant's name), an ISO timestamp, or a `Z`.

Across all: 320 px, no horizontal scroll with a 100-character address; one `h1` per page; every page title ends ` - {portal title}`.

## G. Where this meets the other specs

- The claim page spec and this one share their dead-link and error-summary shapes by design. If the claim page's wording changes, the same change applies to B.
- `surface-business-followups.md` section 3 (one sign-in error pattern) already puts a forgotten-password line under the form; section C here supersedes its wording.
- Nothing here asks W3.2 round 1 for anything. It builds on the pages that round leaves behind.
