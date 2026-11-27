# Surface spec: claim invitation and claim page (flow 2, the owner's half)

W9, 27 Nov. Status: ready for dispatch **after** W3.2 round 1 merges. Not before: W3.2 round 1 items 10 to 15 and 24 already
touch the claim page (`/account/claim`) and its tests. This spec does not re-list them; it is the target wording and states for the
same pages, and says where it differs.

Baseline read on branch `w3.2` (922cc68): `Pages/Account/Claim.cshtml(.cs)`, `Pages/Staff/Business.cshtml`, `Web/Assets/staff-business.js`,
`Infrastructure/Mail/IClaimMailer.cs`, `tests/e2e/flows/f2-claim-and-update.spec.ts`.

Constraints from existing tests, kept by this spec so no new round is created:
the staff button's accessible name matches `/invite|send claim/i`; the staff status text contains `ready in the outbox` and does not match
`/Invitation (emailed|sent)/i` in outbox mode; the claim page has labels matching `/^(new )?password$/i` and `/confirm/i` and a button
matching `/claim|create account|continue/i`; a successful claim lands on `/account` showing the business name.

## 1. Job

Staff give a business owner a one-time link; the owner opens it, proves control of the mailbox, sets a password and takes ownership of
the record. Flow 2. Two users: **staff** (reviewer or administrator, on the business record) and **the owner** (a resident of the
business, on a phone, possibly on a work laptop with scripting restricted).

The one thing that must not happen: the screen says an email was sent when it was not. W8 ux 2 found exactly that; W3.2 round 1 item 28
and the baseline fix it. This spec fixes the words for each mailer once.

## 2. The journey and its entry points

```
Staff queue (/staff/submissions)
  -> an accepted application, in the split view
  -> link "Business record"                      (round 1 item 7)
  -> /staff/businesses/{id}  "Claim invitation" card, button "Send claim invitation"
  -> the mailer: file outbox (demo) or a real mailer (later)
  -> the owner's inbox (real mailer) or the person who reads the outbox (demo)
  -> link in the message  ->  /account/claim?token=...  (public chrome, no sign-in needed)
  -> password form  ->  303  /account  with a success notice
```

Every arrow is a link or a button; nothing is typed. A reviewer reaches the card from the queue in three activations (the application,
`Business record`, the button). The owner reaches the claim page from one link in one message.

The claim page is outside the console shell (public chrome). The sign-in page it can redirect to is `/account/sign-in?next=...`.

---

## 3. Staff side: the "Claim invitation" card (`/staff/businesses/{id}`)

### Words that are true for the mailer registered

The page names the registered mailer (`data-delivery="email" | "outbox" | unknown`, from `IClaimMailer.Delivery`). It is the only thing
that decides these sentences. A page never says "emailed" or "sent to" unless the delivery is `email`.

**Above the button** (`p`, inside the card, after `h2` `Claim invitation`):

| Delivery | Words |
| --- | --- |
| `email` | `Email {contact email} a one-time link, valid for 24 hours. It lets the owner confirm the business, set a password and keep the record up to date. A new link replaces the last one.` |
| `outbox` (the demo) | `Make a one-time link for {contact email}, valid for 24 hours. This system does not send email yet: the link is saved to the outbox, and whoever looks after the outbox passes it on. It lets the owner confirm the business, set a password and keep the record up to date. A new link replaces the last one.` |
| unknown | `Make a one-time link for {contact email}, valid for 24 hours, and hand it to the mailer. How it reaches the owner depends on the mailer. A new link replaces the last one.` |

**Button:** `Send claim invitation` in all three. It is pinned by the e2e (`/invite|send claim/i`), the sentence above the button says what
it does in the demo, and the confirmation below is the honest statement. Changing the label per mailer would break the test for no gain.

**Confirmation** (the live region `p#invite-status.notice[role=status]`, present and empty from first paint). `{until}` is the expiry as
`Nov 28, 2026, 2:05 PM PST` (local date, time and zone abbreviation):

| Delivery | Words |
| --- | --- |
| `email` | `Invitation emailed to {contact email}. The link works once and expires {until}. If it does not arrive, ask the owner to check their spam folder. A new link can be made in about 10 minutes, and replaces this one.` |
| `outbox` | `The claim link for {contact email} is ready in the outbox. It has not been emailed: whoever looks after the outbox passes it on. The link works once and expires {until}. A new link can be made in about 10 minutes, and replaces this one.` |
| unknown | `The claim link for {contact email} was handed to the mailer, and we cannot confirm it was delivered. Ask the owner to check their inbox and spam folder. The link expires {until}. A new link can be made in about 10 minutes, and replaces this one.` |

`ready in the outbox` stays verbatim in the outbox sentence (e2e).

### States

| State | When | What the person sees |
| --- | --- | --- |
| Ready | Role can invite, record has a contact email, not claimed | Card text, button |
| Going out | After click | Status `Making the invitation…`; button `aria-disabled="true"`, never `disabled`; a second click does nothing |
| Done | 202 | Confirmation above; button stays `aria-disabled` for 10 minutes (the endpoint's cooldown), then re-enabled; focus stays on the button |
| Cooldown (429) | A link was made in the last 10 minutes | Error summary, title `The invitation was not sent` for `email`, `No new link was made` otherwise. Body: `A link was made for this business recently, so another cannot be made yet. Try again in about {wait}. The link already made still works. Nothing new was made.` `{wait}` minutes, whole, rounded up |
| Role refused (403) | Viewer | The card does not offer the button at all: `p` `Only a reviewer or an administrator can send a claim invitation.` If it still arrives as 403: summary `No link was made`, body `Your role cannot send invitations. Ask a reviewer or an administrator. Nothing was made.` |
| Not possible (404) | Already claimed, or no contact email | `p` in place of the button: `This business cannot be invited. It may already be claimed, or it has no contact email.` Same words if the POST returns 404 |
| Can't reach the server | Network | Summary `We cannot tell whether the invitation was made`, body `We could not reach the server. Before you try again, look in the outbox, or ask the owner whether a link arrived: a new link replaces the last one.` (for `email`: `...or ask the owner whether an email arrived: ...`) |
| Server error | Other | Summary `No link was made`, body `Something went wrong on our side. Nothing was made. Try again in a moment.` |
| Session ended (401) | | Redirect to sign-in with `reason=ended` (existing) |
| **JS off** | | The button needs script. The card says, in place of a dead button: `Sending an invitation needs JavaScript, and it is not running. Turn it on in your browser, then reload this page.` (existing words, kept). **Target if W4 has capacity, not required:** a plain `<form method="post">` to the page with antiforgery and a 303 back showing the same confirmation in a `.notice` |

All failure summaries use the shape in `surface-business-followups.md` section 3 (`role="group"`, `h2` title, body, takes focus).
The words `outbox`, `mailer` and `token` appear only where the registered mailer makes them true; a **business-facing** sentence never
contains them (section 5).

### Keyboard and announcements (staff card)

Tab: button, then (when shown) the summary's content. Click: focus stays on the button; `Making the invitation…` is announced politely; then the
confirmation, once. On failure focus moves to the summary and its title is read first.

### Acceptance (staff card)

1. With the file outbox, click the button: the `status` region contains `ready in the outbox` and `has not been emailed`, and does **not** contain `emailed to`, `Invitation sent` or `Invitation emailed`.
2. With a mailer whose `Delivery` is `Email`, the `status` region contains `Invitation emailed to {address}`.
3. With an unknown mailer it contains `cannot confirm it was delivered` and neither `emailed` nor `sent`.
4. The sentence above the button matches the delivery; the outbox sentence contains `does not send email yet`.
5. Double-click: one POST; the button is `aria-disabled`, not `disabled`, and `document.activeElement` is the button.
6. A mocked 429 with `Retry-After: 600` shows `about 10 minutes`; no digit string `429` appears.
7. As `staff_viewer` there is no button and the text `Only a reviewer or an administrator can send a claim invitation` is present.
8. The expiry in the confirmation includes a time zone abbreviation.

---

## 4. The message itself (outbox file now; the real mailer later)

The same text for both, so the demo shows what the real mailer will send. Baseline `FileOutboxClaimMailer` hard-codes `the City`
(W3.2 round 1 item 11 fixes the pages; this fixes the message) and prints the expiry as `2026-11-28 14:05:00Z`.

**Subject:** `Claim your business record: {legal name}`  (kept: e2e reads the message by recipient and the legal name in the text).

**Body (plain text):**

```
Hello,

{Tenant.Name} has a record for {legal name}. Use the link below to claim it, set a password,
and keep its details up to date.

{link}

The link works once and expires on {Nov 28, 2026 at 2:05 PM UTC}. If you did not expect this
email, you can ignore it: nothing changes unless you open the link.

Questions? {Email support_email. Call support_phone.}
{Tenant.Name}
```

Rules:
- The contact line uses the tenant's `support_email` and `support_phone`; a missing one is omitted; neither: the line is dropped (no invented contact).
- The expiry is written in UTC with the zone shown. (A tenant time zone setting would be better; it does not exist and is not in the six flows.)
- The link is the only link. No tracking, no images, no HTML part in v1. The business name and tenant name are plain text, never inside the link.
- **Needs a code change outside the shell:** `ClaimInvitationMessage` has `TenantSlug`, `LegalName`, `Link`, `ExpiresAt` and `To`. It needs `TenantName`, `SupportEmail` and `SupportPhone` to say the above. That is W1.1c's/W4's file; this spec only states what the message must say.
- A **real mailer** adds a `From` of `{Tenant.Name}` and an HTML-free multipart; it must not change the wording above, so the owner sees the same sentences in the demo and in production.

Acceptance: the outbox file's `text` contains the tenant's display name, the legal name, one link, `expires on`, `you did not expect this`, and does not contain `the City` unless that is the tenant's name; the expiry does not contain `Z` or an ISO `T`.

---

## 5. Owner side: the claim page (`/account/claim?token=...`)

### Entry and what the page must never do

The owner arrives from one link in a message (a phone mail app, a work webmail, or a file the demo presenter opens). The link is a
credential: the page is `no-store`, sends `no-referrer`, and **a GET consumes nothing** (a mail scanner that fetches the link does not spend
it; baseline already works this way, keep and test it). The page works with scripting off; script only moves focus and blocks a double
submit.

Chrome: public. Footer lead-in must not say `Questions about this form?` here (request R-F3 in `surface-business-followups.md`).

### States

The server decides which of five views renders; the owner never chooses. Title is the `<title>`; the `h1` repeats it except where noted.

| # | View | When | `<title>` and `h1` | Body and primary action |
| --- | --- | --- | --- | --- |
| 1 | **New account** | Link valid, mailbox has no account | `Claim your business` | Lede: `{Tenant.Name} invited you to claim <strong>{legal name}</strong>, so you can keep its details up to date.` Then the form. **Primary: `Create account and claim`**. |
| 2 | **Sign in first** | Link valid, mailbox already has an account | `Claim your business` | `You already have an account with this email address. Sign in to it, and you will come back here to add {legal name}.` **Primary: `Sign in`** (to `/account/sign-in?next=<this link>`). |
| 3 | **Add to account** | Link valid, signed in | `Claim your business` | `You are signed in as {email}. This adds <strong>{legal name}</strong> to your account.` **Primary: `Add this business to my account`**. |
| 4 | **Link no longer works** (410) | Unknown, expired, used or missing | `This link has expired or has already been used` | `A claim link works once, and only for a limited time. To get a new one, contact {Tenant.Name} and ask them to send you a new invitation. <contact line>` Then `Already set a password? <a>Sign in</a>.` No button: **primary is the contact line.** Names nothing about the business. |
| 5 | **Busy** (429 on GET) | Too many attempts from this connection | `Try again in a moment` | `There have been too many attempts from this connection. Wait about {wait}, then open your link again.` No action. |

Sentence 2 is true only while the redirect back works: the baseline passes the claim URL in `next`; W3.2 round 1 item 27 may stage
it in a cookie instead. Whichever is built must still return the owner here after sign-in, or the sentence must say `then open this link again`.

On view 4, a person who clicked twice without scripting may have a working account (the first request succeeded, the second found the
token spent and rendered this page). That is why `Already set a password? Sign in.` is on it, written for that person.

### Form: view 1 (`New account`)

```
Choose a password for your new account. Your account will use the email address this invitation was sent to.
[New password]      hint: At least 12 characters.
[Confirm password]
[Create account and claim]
```

| Element | Spec |
| --- | --- |
| Labels | `New password`, `Confirm password` (match `/^(new )?password$/i` and `/confirm/i`) |
| Hint | `At least 12 characters.` wired with `aria-describedby`. |
| Autocomplete | `new-password` on both (a password manager offers to save it). |
| Too long | If the server enforces a maximum, `Use no more than {N} characters.` on `#password`. Not known; ask W4. The post is already limited to 16 KB. |
| Primary action | One button. Busy text `Creating your account…`; `aria-disabled`, never `disabled`; `data-once` blocks a second submit (script on). |

### Errors (POST)

Summary first, then the `h1`, in the product's one shape: `<div id="error-summary" class="error-summary" role="group" tabindex="-1" aria-labelledby="...">`, `h2` `There is a problem`, a `ul` where **each item links to its field and its text names the field's label** (W3.2 round 1 item 12). The page title is prefixed `Error: `.

| Case | List item(s) |
| --- | --- |
| Password too short | `New password: use at least 12 characters.` -> `#password` |
| Passwords differ | `Confirm password: the two passwords are not the same. Type the new password again in both boxes.` -> `#password-confirm` |
| Both | Both items |
| Too many attempts (429 on POST) | One item, no link: `Too many attempts. Wait about {wait}, then try again.` and `Retry-After` header set |
| Account cannot claim (403) | `This account cannot claim this business. Contact {Tenant.Name} for help.` and the contact line. (Best reading; ask W4 what makes an account ineligible and name it.) |
| Anything else | `Your account was not created. Nothing was changed. Try again.` |

Each field also shows `.field-error` under it (`Error: ` prefix for screen readers, as in `_Field`) and `aria-invalid="true"`. The password field is cleared
after a failed post; nothing is echoed.

### Success

After a successful claim (views 1 and 3) the server answers 303 to `/account`. **The baseline shows no message.** Success is a required
state (`DESIGN-DIRECTION` section 8):

`/account` shows, first in `main`, before the `h1`: `<p id="form-notice" class="notice" tabindex="-1">`

- View 1: `Your account is ready, and {legal name} is now on it. You can update its details below.`
- View 3: `{legal name} was added to your account. You can update its details below.`

`portico.js` already focuses `#form-notice` on load; with script off it is the first content in `main`. The e2e's `expect(page).toHaveURL(businessHome)` and the visible legal name still hold. The message must be carried across the redirect once (a short-lived cookie or `TempData`, W4's call) and not shown again on reload.

### Without JavaScript (from the email link)

Everything above works. What changes:

| Behaviour | With script | Without script |
| --- | --- | --- |
| Focus after a failed post | Moves to the summary (`portico.js`) | Stays at the top of the page; the summary is the first content after the skip link and the `<title>` carries `Error: `, so a screen reader reads the failure first |
| Summary links | Focus the field (`.focus()` and scroll) | Scroll to the field (a bare `#fragment`) |
| Double click on the button | Blocked (`data-once`, `aria-disabled`) | Cannot be blocked client-side: two requests, one claim. The second may render view 4 (see above), which is why view 4 offers sign-in |
| Busy text | `Creating your account…` | None; the browser's own progress |
| Success notice | Focused | First content after redirect |

Nothing else depends on script: no field is hidden, no content is injected, no password is validated in the browser (the `minlength` is
not used: the server is the authority and the same message appears either way).

### Keyboard and announcements (claim page)

Tab order: skip link, [summary links when an error], new password, confirm password, `Create account and claim`, footer links. On load nothing is focused except the summary after
an error. Title announcement on arrival: `Claim your business - {portal title}`. On error: `Error: Claim your business - ...`, then, with script, the summary
group's heading and its list. No live region on this page: every change is a page load.

### Acceptance (claim page)

1. A `GET` of a valid link twice renders the form both times (nothing consumed).
2. View 1 with a 5-character password and script off: the page returns the summary first, `Error: ` in the title, one item that links to `#password` and starts `New password:`.
3. Passwords that differ: the item starts `Confirm password:` and links to `#password-confirm`; both fields have `aria-invalid="true"`.
4. A used or unknown link renders the `This link has expired or has already been used` page with a `mailto:` link to the tenant's `support_email` and a `Sign in` link; the page body names no business.
5. A mocked 429 shows `about N minutes` and no digit string `429`.
6. After a successful claim the URL is `/account`, `#form-notice` is present, holds the legal name and is focused (script on); reloading `/account` does not show it again.
7. With script off, the same journey completes: the form posts, the notice appears, the e2e's `toHaveURL(businessHome)` passes.
8. No business-facing sentence on any of these pages contains `outbox`, `mailer`, `token`, `Retry-After` or a status code.
9. axe clean on views 1 to 5 and on the error state; 320 px no horizontal scroll with a 100-character legal name.

---

## 6. Components

From `main`: `.lede`, `.hint`, `.field`, `.field--error`, `.field-error`, `.error-summary`, `.notice`, `.button`, `.actions`, `.stack`,
`.visually-hidden`, `_Field` (for the field markup and its error wiring).
Arrive with the w3.2 merge: `.card`, `.card--narrow`, `dl.facts`, the `data-once` handler. Requests (all in `surface-business-followups.md`
section 7): R-F1 `_ContactLine`, R-F3 footer lead-in, R-F4 optional `_ErrorSummary`. The claim page and the staff card inline their
markup until those exist; no new stylesheet.

## 7. Differences from the baseline on `w3.2`

| Baseline | Spec | Round 1? |
| --- | --- | --- |
| Staff confirmation per mailer | Kept; adds the expiry zone and the 10-minute note to all three; `unknown` no longer says `handed to mailer` bare | item 28 (done), small additions |
| Outbox text hard-codes `the City`; expiry as `2026-11-28 14:05:00Z` | Tenant name, support contact, human expiry in UTC | NEW (item 11 covers the pages, not the message) |
| Success: 303 to `/account`, no message | `#form-notice` on `/account` | NEW |
| View 4 does not help someone whose first click worked | `Already set a password? Sign in.` | item 15 (contact route) partly |
| Summary items `New password: ...` | Kept; each links and names its label | item 12 |
| `claim_account_not_eligible` shows the server's message | Plain sentence plus contact line | NEW (asks W4) |
| Footer says `Questions about this form?` | Neutral lead-in | NEW (R-F3) |
| Busy title while posting | Keep | item 15 |
| JS-off claim test | Required | item 24 |
