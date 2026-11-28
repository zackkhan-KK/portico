# Surface spec: the claim invitation (staff business page) and the claim page (`/account/claim`)

> **Supersedes** the earlier claim-invitation spec merged to main at `5ef0be6` (`w9/specs-1`), which is replaced by this file. This
> version is the base because it is read against the built pages (BUILT and DELTA against `w3.2`). Folded in from the earlier one:
> **Part C, the invitation message text** (the earlier spec's section 4; this version had none); **B7, the claim page with scripting off**,
> reached from the email link (the second thing that spec was asked for); and **B8, assertions** a test can make. **Dropped from it:**
> reworded staff confirmations (the built words, pinned by the flow 2 e2e, stand); the `role="group"` error summary with a heading on
> the claim page (unification is deferred, W8 triage #10); and the expiry-with-zone-abbreviation on the staff status line (the owner
> is the reader of the expiry, so the zone belongs in the message, Part C). The earlier spec's footer finding is G5 in `surface-business-portal.md`.

Structural half (ux-designer), then the visual half (ui-designer), merged by design-lead, 27 Nov.
Status: READY for dispatch. No code written. Visual delta ids carry a `V-` prefix; `R` ids are requests to frontend-architect.

Flow: **F2** (claim and update). Journey spine and the steps these two screens sit in: `surface-flow2-journey.md`, steps 4 to 8.

Two screens, one handshake. Staff make a one-time link for a business; the owner uses it once.

Baseline: branch `w3.2` at `09c7491e`. `Pages/` = `src/Portico.Api/Pages/`, `Web/` = `src/Portico.Api/Web/`,
`Assets/` = `src/Portico.Api/Web/Assets/`. BUILT = on w3.2, the conformance reference. DELTA = not built. GAP = found here.

---

## Part A. Staff: `/staff/businesses/{id}`

**Job.** Show a staff member one business record and let a reviewer or administrator send its owner a claim invitation.

**Entry point.** Link **Business record** in the application detail (`Assets/staff.js:901`). Rail items **Applications**
and **Data export** are present (`Web/StaffUi.cs:117`); none is current here (D2 in the flow spec). BUILT, with the way
back and the migrated-record door as DELTA D1, D2 and GAP G1 in `surface-flow2-journey.md`.

**Who.** Any staff role reads the page. The button is offered to Reviewer and Administrator only; the endpoint decides
(`Pages/Staff/Business.cshtml.cs:26`). The page writes a `business.read` audit row on every view (`:61`).

### A1. Page layout, top to bottom (BUILT, `Pages/Staff/Business.cshtml`)

1. Back line (DELTA D1).
2. h1 = the legal name.
3. Meta line: "Claimed by its owner" or "Not yet claimed", then "record source: {source}" (`:27`).
4. `dl.facts`: Doing business as, Contact name, Contact email, Contact phone, Address, Website. Empty values read "Not given" (`:30-35`).
5. Section "Claim invitation" (a `.card`), only where the invitation endpoint is served (`:38`, the surface check).

| ID | Kind | Change |
| --- | --- | --- |
| A-D1 | DELTA | The meta line prints the stored value raw: `portal`, `migration`, `staff` (`db/migrations/001_schema.sql:65`). Words a clerk reads: **Online application**, **Migrated from the old system**, **Added by staff**. Line becomes "Not yet claimed · Added by staff". |
| A-D2 | DELTA | "Not given" appears for a missing contact email too, where it means "no invitation possible". Keep the word, and the invitation card says why (A2 row 5). |

### A2. The invitation card, every state

The card holds a polite live region (`#invite-status`, `role=status`) and an empty slot (`#invite-alert`) from first paint
(`Business.cshtml:43-44`), so a result is announced.

| # | State | Condition | The card says | Built |
| --- | --- | --- | --- | --- |
| 1 | No card | Invitation endpoint not served here | Nothing; the section is absent | BUILT `:38` |
| 2 | Ready, mailer sends email | Unclaimed, has email, Reviewer+, `Delivery = email` | "Email the owner a one-time link, valid for 24 hours, at **{email}**. It lets them confirm the business, set a password and keep the record up to date. A new link replaces the last one." Button **Send claim invitation** | BUILT `:49` |
| 3 | Ready, outbox | same, `Delivery = outbox` | "Make a one-time link, valid for 24 hours, for **{email}**. It is put in the outbox, not sent to an inbox: whoever looks after the outbox passes it on. It lets the owner confirm the business, set a password and keep the record up to date. A new link replaces the last one." Same button | BUILT `:53` (W8 ux 2, done) |
| 4 | Ready, other mailer | same, `Delivery = unknown` | "Make a one-time link, valid for 24 hours, for **{email}** and hand it to the mailer. How it reaches them depends on the mailer. A new link replaces the last one." Same button | BUILT `:57` |
| 5 | Already claimed | `account_id` is set | "This business has already claimed its record." No button | BUILT `.cs:72` |
| 6 | No contact email | Unclaimed, email blank | "There is no contact email on record, so there is nowhere to send an invitation." | BUILT `.cs:73`; **DELTA A-D3** adds "An email address can't be added from this page." |
| 7 | Viewer | Role below Reviewer | "Reviewers and administrators can send invitations." No button | BUILT `.cs:74` |
| 8 | JavaScript off | | Under the intro: "Sending an invitation needs JavaScript, and it isn't running. Turn it on in your browser, then reload this page." The button is present but does nothing | BUILT `:59` (W3.2 item 13 pattern) |
| 9 | Sending | Click | Status: "Making the invitation…". Button `aria-disabled="true"`, label unchanged, still focusable. Further clicks do nothing | BUILT `staff-business.js:44-47` |
| 10 | Success, email | 202 and `data-delivery=email` | Status: "Invitation emailed to {email}. The link works until {date and time}. A new link can be made in about 10 minutes." | BUILT `:63,66` |
| 11 | Success, outbox | 202 and `outbox` | "The invitation link for {email} is ready in the outbox. It has not been emailed: whoever looks after the outbox passes it on. The link works until {date and time}. A new link can be made in about 10 minutes." | BUILT `:64,66`. Must never say "emailed" or "sent" |
| 12 | Success, other | 202 and `unknown` | "The invitation for {email} was handed to the mailer. Ask the owner to check that it arrived. The link works until {date and time}. A new link can be made in about 10 minutes." | BUILT `:65` |
| 13 | After success | | Button stays `aria-disabled` for 10 minutes (the endpoint's cooldown), then re-enables. A reload re-enables it at once; a press then gives row 14 | BUILT `:68` |
| 14 | 429, cooldown | Endpoint refuses | Alert: "An invitation was sent to this business recently, so another cannot go yet: try again in about {n} minute(s). The link already sent still works. Nothing new was sent." Focus on the alert | BUILT `:72-75`. Wait is minutes, rounded up, minimum 1 |
| 15 | 403 | Role refused | "Your role can't send invitations. Ask a reviewer or an administrator. Nothing was sent." | BUILT `:76` |
| 16 | 404 | Claimed or no email by the time of the click | "No invitation can be sent for this record: it may already be claimed, or it has no contact email. Nothing was sent." | BUILT `:77` |
| 17 | 5xx | | "We couldn't make the invitation. Nothing was made. Try again in a moment." | BUILT `:78` |
| 18 | No network | | "We couldn't reach the server, so we can't tell whether the invitation was made. Check your connection. Before you try again, look in the outbox (or ask the owner whether a link arrived): a new invitation replaces the last link." | BUILT `:81` |
| 19 | Session ended (401) | | Redirect to `/staff/sign-in?next=...&reason=ended` | BUILT `:55` |

| ID | Kind | Change |
| --- | --- | --- |
| A-D3 | DELTA | Row 6 gains a second sentence: "An email address can't be added from this page." Staff cannot edit a record, so a record with no email is stuck; the page should say so instead of implying a next step. (Backend scope to add staff edit is out of bounds; this is wording only.) |
| A-G1 | GAP | Rows 3 and 11 are true and weak for a buyer: "whoever looks after the outbox passes it on" is a person in the demo, not a product. The link is a credential and must not be shown on screen. The real fix is a real mailer (PILOT-READINESS gap 12). No UI change; the demo script must name who passes the link. |

### A3. Page-level states

| State | Shows | Built |
| --- | --- | --- |
| Throttled (staff request ceiling) | h1 "Too many requests". "You are making requests faster than this console allows. Wait {n seconds or minutes}, then reload this page. Nothing was changed." Status 429 with Retry-After | BUILT `:11-15` |
| Not found (id absent, malformed, or another organisation's) | Title "Business not found". h1 "Business not found". "There is no such business record in this organisation." Button **Back to applications**. One page for all three causes: no existence oracle | BUILT `:16-21` |
| Loading | None. The page is server-rendered; the browser's own load indicator is the state | BUILT |
| Server fault | G2 in `surface-flow2-journey.md` | GAP |
| Over-length, duplicate submission | None possible: no text input; a double press is blocked at row 9 and by the cooldown at row 14 | BUILT |

### A4. Keyboard and screen reader (Part A)

Tab order: skip link, **Sign out** (command bar), rail links, then main: back link (D1), **Send claim invitation**.
After a press focus stays on the button. A failure moves focus to the alert (`staff-business.js:35`). Success is spoken by
`#invite-status`; no focus move. The page title is "{Legal name} - {Portal title}". The card is a `section` labelled by its
h2 "Claim invitation". The email is in `<strong>` and in `#contact-email`; do not rely on colour for the "claimed" state, the
words carry it.

---

## Part B. Owner: `/account/claim?token=`

**Job.** Let the person holding a claim link prove it, set a password if they have no account, and bind the business to
their account. One link, one use.

**Entry point.** The link in the invitation message (flow spec step 6). There is no navigation to this page: it is reached
only by the link, and by **Sign in** returning to it (`SignInHref`, `Pages/Account/Claim.cshtml.cs:31`). The page sets
`Cache-Control: no-store` and `Referrer-Policy: no-referrer` (`:125-126`): the link is the credential.
Its chrome is the public one (header with the organisation, footer with the tenant's contact line) until the visitor is signed in.

Works with JavaScript off: every action is a form post answered by a redirect or a page. The only script is
`Assets/portico.js` (focus to the error summary, link-to-field focus, one-submit guard).

### B1. States

Title is set per state (`Claim.cshtml:6-11`). Server state is `ClaimState`.

| # | State | When | h1 and body | Action | Built |
| --- | --- | --- | --- | --- | --- |
| 1 | **New account** | Valid link, nobody signed in, no account for the invited mailbox | Title and h1 "Claim your business". Lede: "You have been invited to claim **{Legal name}** in your own account, so you can keep its details up to date." Card: "Choose a password for your new account. Your email address is the one this invitation was sent to." Fields: **New password** (hint "At least 12 characters."), **Confirm password**. Both `autocomplete="new-password"`, required | Button **Create account and claim**; busy label "Creating your account…" | BUILT `:48-71` |
| 2 | **Sign in first** | Valid link, an account already exists for the invited mailbox, nobody signed in | h1 "Claim your business", lede as above. Card: "You already have an account with this email address. Sign in first, then open this link again to add the business to it." | Link styled as button **Sign in**, to `/account/sign-in?next=/account/claim?token=...` | BUILT `:73-79`; words **DELTA D5a** |
| 3 | **Signed-in add** | Valid link, a business account is signed in | h1 and lede as above. Card: "You are signed in. This adds the business to your account." | Button **Add this business to my account**; busy label "Adding the business…" | BUILT `:80-88`; words **DELTA D5b** |
| 4 | **Gone** | Unknown, expired, already used, already claimed, replaced by a newer invitation, or no token at all: one answer, status 410, names nothing | Title "This link is no longer valid". h1 "This link has expired or has already been used". "An invitation link works once, and only for a limited time. To get a new one, contact {Tenant name} and ask them to send you a new invitation, or **sign in** if you already have an account." Then "Email {support email}. Call {support phone}." where set | Links: **sign in** (`/account/sign-in`), mailto, tel | BUILT `:17-27` (W3.2 item 15); **DELTA D5c** adds "replaced" |
| 5 | **Busy** | The lookup was throttled (429) | Title "Try again in a moment". h1 "Try again in a moment". "There have been a lot of attempts from this connection. Wait {n seconds or minutes}, then open your link again." Status 429, Retry-After set | None; the link in the email is the retry | BUILT `:29-32` |
| 6 | **Password error** | Post with a password under 12 characters or two that differ | Title "Error: Claim your business". Error summary first, focused: "Your account was not created." then one list item per problem, each a link to its field: "New password: Use at least 12 characters." and/or "Confirm password: The two passwords are not the same. Type the new password again in both boxes." Inline `.field-error` under the field, `aria-invalid="true"`, `aria-describedby` includes the error id. Both boxes come back empty; a password is never echoed | Same button | BUILT `.cs:57-70`; **DELTA D5d** |
| 7 | **Post throttled** | 429 on the post | Error summary: "Too many attempts. Wait {n minutes}, then try again." Form stays; token kept; boxes empty. Status 429 | Same button | BUILT `.cs:92-96` |
| 8 | **Post failed** | Any other refusal | Error summary: "Your account was not created. Nothing was changed. Try again." | Same button | BUILT `.cs:94`; wrong words when signed in, **DELTA D5b** |
| 9 | **Not eligible** | Signed in, but the account may not claim (403) | Error summary from the API: "This account cannot claim a business yet. Confirm your email address first." Status 403, state 3 form below it | | BUILT `.cs:84-87`; **DELTA D5b** (no "confirm your email" step exists) |
| 10 | **Busy button** | Between submit and the next page | Button `aria-disabled`, label changes to the busy text, second submit blocked; focus stays on the button | | BUILT `Assets/portico.js:11-26` |
| 11 | **Success** | Claim accepted | 303 to `/account` | | BUILT `.cs:73`; notice **DELTA D4** (flow spec) |
| 12 | **Too large** | Post over 16 KB | Standalone page "What you sent is too large... remove or shrink the largest files" | | BUILT; wrong for a form with no files, **DELTA** in `surface-business-portal.md` |
| 13 | **Cross-site post** | Origin check fails | Plain text "This request didn't come from this site, so it was refused. Nothing was changed." No shell | | BUILT `Web/BusinessUi.cs:99`. Not reachable by a normal visitor |

A business **already claimed** is not a separate screen. Its tokens are spent when it is claimed, so any link for it is state 4,
and state 4's **sign in** link is the owner's way back. A business with **no contact email** cannot have a link at all
(the invitation endpoint refuses it, Part A row 6), so the claim page has no such state.

### B2. Deltas

| ID | Kind | Change | Answers |
| --- | --- | --- | --- |
| D5a | DELTA | State 2 words. After **Sign in** the visitor returns to this page by itself (`SafeNext` allows `/account/claim?token=...`), so "open this link again" is wrong. New: "You already have an account with this email address. Sign in with that address and you will come straight back here to add the business to it." Do not print the address (the link holder is not yet proven). | Found here |
| D5b | DELTA | States 3, 8, 9 by who is acting. State 3 body: "You are signed in as **{email}**. This adds the business to that account." plus the portal account nav (`_AccountHeader`, with **Sign out**), so a person signed in as the wrong account can leave. State 8 when signed in: "The business was not added. Nothing was changed. Try again." State 9: "This account can't claim a business yet. Contact {Tenant name}: {email}, {phone}." The present text sends the owner to a step that does not exist. | Found here |
| D5c | DELTA | State 4 adds "or has been replaced by a newer one" ("This link has expired, has already been used, or has been replaced by a newer one"). Staff are told that a new link replaces the last (`Business.cshtml:49`), so an owner with two messages should be told why the old one is dead. | Found here |
| D5d | DELTA | State 6 shows both problems at once when a password is both short and mismatched (now only the short one is shown, then the mismatch on the next try). A password over 1,024 characters says "Use no more than 1,024 characters." (now "Use at least 12 characters.", which is false). `maxlength` is not set on the inputs, by design for a paste. | Found here |

### B3. The things this page must never say or do

- Never the invited email address before the link is proven.
- Never "Invitation sent" for the staff action (W8 ux 2 is done; Part A rows 10 to 12).
- Never `claim_token_invalid`, `sign_in_required`, a status code, or "token". The word the owner sees is **link**.
- Never echo a password. Never cache the page. Never send the link in a Referer.

### B4. Keyboard and screen reader (Part B)

| Moment | Focus | Announced |
| --- | --- | --- |
| First load, states 1 to 5 | Top of the page; skip link first | Page title ("Claim your business" or the dead-link title); h1 |
| After a failed post (states 6 to 9) | The error summary (`#error-summary`, `tabindex=-1`), moved by `portico.js` and first in the DOM so it is first with no script | The summary with its role "alert", then the page title with "Error: " |
| Activating a summary link | The field it names (`portico.js:40-47`); scrolled to the centre | The field label, its hint and its error through `aria-describedby` |
| Press of the button | Stays on the button, `aria-disabled` | The busy label replaces the button name, so it is read on the next focus. No live region: the page changes in under a second |
| After success | The notice `#form-notice` (D4) | "{Business name} is now on your account." |

Tab order, state 1: skip link, **New password**, **Confirm password**, **Create account and claim**, then the footer's contact links.
State 2: skip link, **Sign in**, footer. State 3: skip link, account nav (D5b), **Add this business to my account**.
No state uses a placeholder as a label. Each input has a visible `<label>`; the hint is a `<p>` tied by `aria-describedby`.

### B5. Components

Shared, existing names: `.card`, `.card--narrow`, `.stack`, `.field`, `.field--error`, `.field-error`, `.hint`, `.lede`,
`.error-summary`, `.button`, `.actions`, public chrome with the tenant footer (`Pages/Shared/_Layout.cshtml:108`).
Portal-only: `_AccountHeader` (D5b adds it to state 3). New, requested: none.

### B6. Not verified

- What `claim_business` returns for a signed-in account whose email does not match the invitation's mailbox. If it is the
  dead-link page, the wrong-account owner never sees state 9 and D5b's account line is what tells them.
- Whether state 9 is reachable at all: accounts are created only by a claim, which verifies the mailbox
  (`PromoteToVerifiedBusinessAsync`), so an unverified account may not exist in v1.

### B7. The claim page with scripting off, from the email link

Everything on this page works with no script: the server decides the state, every action is a form post answered by a redirect or a
page, and a **GET consumes nothing** (a mail scanner that opens the link does not spend it). Script only moves focus to the summary,
makes a summary link focus its field, and blocks a double submit.

| Behaviour | With script | Without script |
| --- | --- | --- |
| Focus after a failed post | To the summary (`portico.js`) | Stays at the top; the summary is the first content in `main` and the title carries `Error: `, so a screen reader reads the failure first |
| A summary link | Focuses the field | Scrolls to the field (a bare `#fragment`) |
| Double click on the button | Blocked (`data-once`, `aria-disabled`) | Two requests, one claim. The second finds the link spent and renders state 4, which is why state 4 offers **Sign in** and says so: "Already set your password? Sign in." (DELTA D7, below) |
| Busy label | "Creating your account…" | None (the browser's progress) |
| Success notice | Focused (`#form-notice`) | First content after the redirect |

No field is hidden, nothing is injected, no password is checked in the browser: the server is the authority and the same message appears either way.

| ID | Kind | Change |
| --- | --- | --- |
| D7 | DELTA | State 4 (Gone) adds a line, `Already set your password? <a href="/account/sign-in">Sign in</a>.` written for the person whose first click worked and whose second found the link spent. The built page has "or **sign in** if you already have an account" inside the paragraph; this makes it a line of its own, after the contact line. |

### B8. Assertions a test can make (claim page)

1. A `GET` of a valid link twice renders the form both times (nothing consumed).
2. A post with a 5-character password and scripting off returns the summary first, `Error: ` in the title, one item starting `New password:` that links to `#password`; both boxes come back empty.
3. Different passwords: an item starting `Confirm password:` linking to `#password-confirm`; both fields `aria-invalid="true"`.
4. A used, expired, replaced or unknown link renders state 4 with the same words for each, a `mailto:` link to the tenant's `support_email` when set, and a **Sign in** link, and names no business.
5. A mocked 429 shows `about N minutes` and no digit string `429`.
6. After a successful claim the URL is `/account`, `#form-notice` holds the business name and is focused (script on); reloading does not show it again.
7. With scripting off, the same journey completes and the e2e's `toHaveURL(businessHome)` passes.
8. No sentence on these pages contains `outbox`, `mailer`, `token`, `Retry-After` or a status code (the word is **link**).
9. axe clean in states 1 to 9; 320 px, no horizontal scroll with a 100-character business name.

---

## Part C. The invitation message (outbox file now, a real mailer later)

The same words in both, so the demo shows what production will send. A real mailer must not change them. Built: subject
`Claim your business record: {legal name}`, a plain-text body from `FileOutboxClaimMailer` that says "has a record with the City" and prints
the expiry as `2026-11-28 14:05:00Z`. DELTA D8 replaces the body.

**Subject (kept, the e2e reads by recipient and name):** `Claim your business record: {legal name}`

**Body, plain text, one link, no HTML part:**

```text
Hello,

{Tenant.Name} has a record for {legal name}. Use the link below to claim it, set a password,
and keep its details up to date.

{link}

The link works once and expires on {Nov 28, 2026 at 2:05 PM UTC}. If you did not expect this
email, you can ignore it: nothing changes unless you open the link.

Questions? {Email support_email. Call support_phone.}
{Tenant.Name}
```

| ID | Kind | Change |
| --- | --- | --- |
| D8 | DELTA | Body as above. `{Tenant.Name}` replaces the hard-coded "the City" (W3.2 round 1 item 11 fixed the pages, not the message). Expiry is a date and a time with the zone written ("UTC"), not an ISO string. The contact line uses the tenant's `support_email` and `support_phone`; a missing one is omitted, and with neither the line is dropped (nothing invented). The link is the only link; the business and tenant names are plain text, never part of it. `ClaimInvitationMessage` needs `TenantName`, `SupportEmail`, `SupportPhone` (the mailer's owner builds them). |

Assertions: the outbox file's `text` contains the tenant's display name, the legal name, exactly one link, `expires on` and `If you did not expect this`; it does not contain `the City` unless that is the tenant's name, and the expiry contains no `T` separator and no `Z`.

---

# Visual half

Pairs with `claim-invite` (ux-designer). Two surfaces: the staff invite card on `/staff/businesses/{id}` (console chrome, rail)
and the owner's `/account/claim` page (public chrome signed out, console chrome signed in). Built on w3.2; this is what each
state looks like and what to change. All solid: no glass. Tokens only; no new token.

### 1. Tokens, type, spacing as applied

| Element | Type | Space | Tokens |
| --- | --- | --- | --- |
| Page `h1` | 1.75 rem / 700 / 1.25, margin-bottom 0.75 rem | | ink |
| Card `h2` ("Claim invitation") | 1.25 rem / 700 | card padding 1 / 1.25 rem, margin-bottom 1.25 rem | ink on surface |
| Body, paragraph | 1.0625 rem / 1.55, margin-bottom 1 rem | | ink |
| `.lede`, `.hint`, `.meta` | 1.0625 / 0.9375 / body rem, muted | hint margin 0.15 rem 0 0.4 rem | muted (7.69 on surface, 7.04 on base) |
| Labels | body size, 600 | field gap 1 rem in `.stack` | ink |
| Inputs | body size, min height 2.75 rem (44 px), 2px `border`, radius 0.25 rem | padding 0.5 / 0.65 rem | border 4.97:1 on surface |
| Buttons | body size, 600, min height 2.75 rem, padding 0.6 / 1.5 rem | actions gap 0.75 rem | accent, accent-contrast |
| Claim card | `.card.card--narrow` (28 rem) in `.wrap` (44 rem), left aligned | | surface, border |

Inconsistency: fields are 1 rem apart in the claim card (`.stack`) and 1.25 rem on the registration form. Leave for the demo (changing
`.stack` touches the staff sign-in, flow 3); list in NOTES.

### 2. Staff invite card: one primary, and where the result goes

Primary: **Send claim invitation** (filled `.button`). It is the only button in the content area. Nothing else on the page competes.

Today the result (`#invite-status`) and the failure (`#invite-alert`) sit **above** the explanatory paragraph and the button. The
card therefore grows downward when a result arrives, and the button the person just pressed moves from under the pointer. **Move both
to directly under the `.actions` row** (V-D11): the button does not move; the result appears where the eye already is. The live regions are
still present from first paint, so announcement is unchanged.

| State | Visual | Component | Verdict |
| --- | --- | --- | --- |
| Not served (feature off) | the card is absent. Not a state to draw | | built |
| Cannot invite (role, already claimed, no email) | card, `h2`, one paragraph giving the reason in ink. **No disabled button**: a greyed button that cannot be explained is worse than none | `.card` | built |
| Ready, delivery known | paragraph names the address in `<strong>` and says in plain words whether it is emailed or put in the outbox (the three delivery wordings); then the button | `.card` | built |
| Busy | `aria-disabled=true`: muted text on `base` 7.04:1, 2px `border` outline 4.55:1 on `base` (4.97:1 on the white card), `cursor:not-allowed`; add `aria-busy=true` for `cursor:progress`. Announced "Making the invitation..." in the status region. Keyboard focus stays on the button | `.button[aria-disabled]` | **hover defect (R1)**: under the pointer the label is 2.15:1 |
| Success | `.notice`: white, 4px accent bar, ink text 16.52:1. Says what is true now: "ready in the outbox, not emailed" or "emailed to ..." or "handed to the mailer", the expiry, and "a new link can be made in about 10 minutes". The word "sent" is used only for delivery `email`. No check glyph: nothing has reached an inbox | `.notice` | built; **the notice must not collapse to nothing**: `.notice:empty` (R2) |
| After success (10 minutes) | button stays `aria-disabled` and grey with the same label; the notice beside it says why. No countdown | | built; acceptable |
| 429 cooldown | `.error-summary` (3px error border, error-surface), focus ring error. Sentence ends "Nothing new was sent." Minutes in `<strong>`. **No retry control** | `.error-summary` | wording built; `<strong>` V-D11 |
| 403, 404, 5xx, network failure | `.error-summary`, same, one sentence of what failed and what to do. The network sentence tells the reader to check the outbox before trying again, because a retry replaces the last link | `.error-summary` | built |
| No JavaScript | the card's paragraph is readable; the button cannot work. Replace the plain `<noscript><p>` with the same `.error-summary` the exports and queue pages use, so a missing capability looks the same everywhere (V-D11) | `.error-summary` | V-D11 |

### 3. Claim page, four screens and four non-screens

Hierarchy: `h1`, `.lede` naming the business in `<strong>`, then one `.card--narrow` holding the form or the message. The business name
wraps (`overflow-wrap:anywhere`). The primary is the only filled button in the card.

| State | Visual | Primary |
| --- | --- | --- |
| New account | card: sentence, "New password" (hint "At least 12 characters."), "Confirm password", button | **Create account and claim** |
| Account exists, not signed in | card: sentence, then an `a.button` "Sign in" | **Sign in** |
| Signed in | card: sentence, button. Console chrome (email in the bar) | **Add this business to my account** |
| Busy (post in flight) | label swaps to the `data-busy` text, `aria-disabled`, grey as in section 2 | |
| Error summary + field errors | summary first in `main` (above the `h1`), focus ring 3px error. Each entry is a link naming the field. Field: 2px error border, error-surface fill, bold error message under it, `aria-invalid`. The password value is never refilled (the field is empty in the render) | |
| 429, form POST | the summary sentence "Too many attempts. Wait <strong>N minutes</strong>, then try again." No retry control | |
| 429, link GET (`ClaimState.Busy`) | `h1` "Try again in a moment", paragraph with the wait in `<strong>`. Plain page; nothing to press | none |
| Link expired or used (`Gone`) | `h1`, one paragraph, then the contact route in a `.card.card--narrow` holding `dl.facts` (Email, Phone) as links; "sign in" is an inline link. No button: contacting the City is the only route and a mailto is a link | none |
| Not found / no tenant | 404 plain page | none |

The error summary has no heading on this page (Register's does). Visual consequence: the box is identified only by its border, fill and
its first sentence. That sentence must state the failure ("Your account was not created."); it does. Unifying the markup is deferred (W8 #10).

### 4. Shippable checks

| Check | Pairs and result |
| --- | --- |
| Text contrast | ink on surface 16.52; ink on base 15.12; ink on error-surface 14.69; muted on surface 7.69; error on surface 7.22 (field message on the white card); error on error-surface 6.42 (summary links); accent on surface 8.44 (links); white on accent 8.44 (primary label); tenant #115c47: 7.94 on surface, white on it 7.94 |
| Non-text 3:1 | input border 4.97 on surface; error border 6.42 against error-surface and 7.22 against the card; notice bar 8.44; focus ring accent 8.44 / 7.72 / 7.50 on surface / base / error-surface |
| Focus ring | 3px solid accent, 2px offset, present on every control; summary links move focus to the field (script), and the fragment still scrolls with script off |
| 320 px | rendered at 320 and 640 CSS px, no horizontal scroll: card 28 rem shrinks to the screen, long emails and business names wrap |
| 200 % text | passes at 640 px (rendered); at 320 px / 200 % the staff page's rail overflows (R5 in `flow2-journey.ui.md`); the claim page has no rail and passes |
| No JavaScript | claim: fully works (post, error summary above the `h1`, fragment links). Busy swap and focus-to-summary are enhancements. Staff invite: cannot work, says so |
| Colour not alone | every error has words; every status has words. The success notice and the error summary differ by bar versus full border and by words |

### 5. Requests to frontend-architect

| Id | Request | Why | Smallest version | Risk to flows 3 and 4 |
| --- | --- | --- | --- | --- |
| R1 | Button cascade re-order in `portico.css` (secondary, quiet, disabled after `.button:hover`) | busy and disabled buttons are unreadable under the pointer; secondary variants are dead | cut and paste of 6 lines | visible on F3 decision buttons: needs a before / after for the supervisor (ruling 14.6) |
| R2 | `.notice:empty {margin:0;padding:0;border:0}` | stray empty bar on the Business page | 1 rule | none |
| R7 (part) | `.card > .state` flat; main width cap on signed-in portal pages | claim (signed in) card and `/account` look unfinished full width | business.css, 3 rules | none (portal only) |

### 6. Deltas for the feature page owners

| Id | Delta | File |
| --- | --- | --- |
| V-D11 | Move `#invite-status` and `#invite-alert` under the `.actions` row; minutes in `<strong>`; `noscript` becomes `.error-summary`; add `aria-busy` with `aria-disabled` | `Staff/Business.cshtml`, `staff-business.js` |
| V-D4 | `<span class="visually-hidden">Error: </span>` before the field messages | `Claim.cshtml` |
| V-D6 | Gone page contact in `.card.card--narrow` + `dl.facts`; wait in `<strong>` | `Claim.cshtml` |
