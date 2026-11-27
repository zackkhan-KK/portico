# Surface spec: business-portal and staff-console follow-ups (W4.3)

W9, 27 Nov. Status: ready for dispatch **after** W3.2 round 1 merges. Not before.

This covers only the four W8 findings the triage accepted for W4.3 (`docs/reviews/W8-cycle1-triage.md`): ux 3, ux 7, ux 9, ux 10.
It deliberately **does not** re-spec anything on `docs/reviews/W3.2-round1.md`. Where a W3.2 item touches the same page the item number is
named and this spec adds nothing to it. W3.2 is mid-rework and finishes on its own list (ruling 14.8).

Pages touched (all exist on `w3.2` or `main`; none is new):

| Page | Route | Built by | Branch |
| --- | --- | --- | --- |
| Business sign-in | `/account/sign-in` | W3.2 | `w3.2` |
| Your account, Your applications | `/account`, `/account/submissions` (`_ApplicationList`) | W3.2 | `w3.2` |
| Staff sign-in | `/staff/sign-in` | W4.2 | `main` |
| Staff command bar (every staff page) | `ShellModel.CommandBar` in `_Layout` | shell | `main` |

Components are those on `main` `portico.css` and `_Layout.cshtml` unless marked. Requests to `frontend-architect` are in section 7.

## 0. Open questions (best reading used; none blocks)

| # | Question | Best reading used |
| --- | --- | --- |
| Q1 | Can tenant staff restore a forgotten password at all today? No reset endpoint exists on `w3.2`; a claim link only works for a mailbox with no account. | No. The contact line promises nothing but contact. If a reset path is built later the sentence changes (section 3). **A contact line that leads to staff who cannot help is a dead end; the owner should decide whether a reset is in scope. This is not a design call.** |
| Q2 | Is `staff_user.display_name` on the session, or one query away? | One query per request, cached. Fallback to email. |
| Q3 | Does the page model know the role when it builds the shell? | Yes (page models have `Role`). |
| Q4 | W8 ux 3 says the contact line "needs W2.5's tenant contact setting". | It does not. `TenantView.SupportEmail` and `SupportPhone` exist on `main` (from `tenant.branding`) and Lake Forest and Other City are seeded. Use them. If W2.5 renames the setting, only the partial in R-F1 changes. |

---

## 1. "More information needed" (W8 ux 3)

### Job, user, entry

A business owner whose application is waiting on them (`needs_info`) knows what is being asked and how to answer. Flow 2 reaching back
from flow 3: staff select **Request more information** in the review queue; the owner then sees it here.

Entry: the owner signs in, lands on **Your account** (`/account`), and sees it under **Your applications**; the full list is at
**Your applications** (`/account/submissions`). Both render the same partial, `_ApplicationList`, so one change covers both.
Nothing is emailed when staff request information (no flow does that), so the portal is the only place the owner learns of it. The
spec does not add an email.

### What shows

In `_ApplicationList`, for a row whose status **key** is `needs_info` (match on the key, never on the label, because a form can rename
the label), render directly under the status pill:

```
<div class="notice">
  <p><strong>We need more information from you.</strong></p>
  <p>We cannot finish reviewing this application until we have it. Contact {Tenant.Name} and give your reference, <strong>{reference}</strong>.</p>
  {_ContactLine}
</div>
```

`.notice` is the existing component (accent left rule, no live-region role). It is static text in the list, so it is not `role="status"`:
nothing changes while the owner watches.

If `reference` is null (older record): `...and say which application this is.` instead of the reference sentence.

`{_ContactLine}` (R-F1) renders, in this order and only for what is configured:

| Tenant has | Words |
| --- | --- |
| Email and phone | `Email <a href="mailto:{email}">{email}</a> or call <a href="tel:...">{phone}</a>.` |
| Email only | `Email <a href="mailto:{email}">{email}</a>.` |
| Phone only | `Call <a href="tel:...">{phone}</a>.` |
| Neither | `Contact {Tenant.Name} directly.` (no invented details) |

`tel:` uses `TenantView.SupportPhoneHref`, which is null for an unusable number; then the phone is plain text.

### States of the notice

| State | Behaviour |
| --- | --- |
| Populated | As above. The status pill still reads `Needs more information` (or the form's own label); the notice does not replace it. |
| Contact not configured | `Contact {Tenant.Name} directly.` A tenant with no contact is a tenant-setup defect, not an owner problem, but the owner still gets a true sentence. |
| Any other status | No notice. |
| Loading, empty, error | Unchanged from `Index.cshtml` (server-rendered; there is no loading state and the empty state is `You have not submitted any applications yet...`). |
| JS off | Identical. This is server-rendered HTML with no script involved. |

The notice never says what is missing: the reviewer's note is internal staff text (it is excluded from the export for the same reason).
Exposing it is a product decision, not a wording one; if wanted it is a new feature (a message to the applicant), and goes in `docs/NOTES.md`.

Primary action: the contact link. There is no button; a form cannot answer a question the portal cannot receive.

### Focus, announcements

No focus change (static content). A screen reader reads the row as: reference, form title, `Submitted {date}`, status pill, then
`We need more information from you.` and the rest. The row order puts the notice after the pill so the status is read first.

### Acceptance

1. Seed an application, set it to `needs_info` as staff, sign in as the owner: `/account` shows `We need more information from you.` and the reference, inside `.notice`, once for that row only.
2. The same text appears on `/account/submissions`.
3. The contact line contains a `mailto:` link to the tenant's `support_email` and, when set, a `tel:` link to `support_phone`.
4. A tenant with neither shows `Contact {Tenant.Name} directly.` and no `mailto:` or `tel:` link.
5. A form that renames the label (for example `Waiting on you`) still shows the notice (the test keys on status, not label).
6. No other status shows the notice. axe clean; 320 px no horizontal scroll.

---

## 2. One word for the submitted date (W8 ux 10)

**The word is "Submitted".** Why: it is already the staff console's word (the status filter, the list column, the detail `Submitted`)
and the `submitted` status; "Sent" appears only in the portal (`_ApplicationList.cshtml`: `Sent <time>`). The Register confirmation says
`Submission received`, which is a different event and stays.

| Where | Today | Becomes |
| --- | --- | --- |
| `_ApplicationList`, date meta line | `Sent March 14, 2026` | `Submitted March 14, 2026` |
| Empty state on `/account` | `You have not sent any applications yet.` | `You have not submitted any applications yet.` |
| `Index.cshtml` link | `See all your applications` | unchanged |
| Staff list column, detail `dt` | `Submitted` | unchanged |

Decision date stays `Decided {date}`. Date format in the portal stays `MMMM d, yyyy` inside `<time datetime>`; the staff console's
`dateStyle: medium` format is a different surface and is not changed here.

Acceptance: a search of the rendered portal pages for `Sent ` followed by a date returns nothing; `Submitted ` followed by a date
appears once per row. `grep` for the string `>Sent` in `Pages/Account/**` is empty.

---

## 3. One sign-in error pattern for business and staff, and a forgotten-password line (W8 ux 9)

### Job, user, entry

A returning business owner or staff member signs in and, when it fails, understands what happened and what to do. Flows 2 and 3.
Entry points are unchanged: `/account/sign-in` (reached from the portal, from a claim link whose mailbox has an account, and from
`next=` redirects) and `/staff/sign-in` (reached from any staff URL when signed out).

### The pattern (identical in both)

The same shape as `Register/Form.cshtml` (W2.1 rounds 1 to 3), so a person meets one error shape across the product:

```
<div id="error-summary" class="error-summary" role="group" tabindex="-1" aria-labelledby="error-summary-title">
  <h2 id="error-summary-title">There is a problem</h2>
  <ul>
    <li>{message}</li>               <!-- or <li><a href="#email">{message}</a></li> when it is about one field -->
  </ul>
</div>
<h1>Sign in</h1>   <!-- the summary comes first in the reading order, the h1 after it -->
```

- Summary **before** the `h1`, in the page's first position in `<main>`. `role="group"` with a heading, not `role="alert"` (focus moves to
  it; an alert on top would announce twice).
- Focus moves to the summary after a failed sign-in (business: `portico.js` already does this for `#error-summary`; staff: the script
  calls `.focus()` on it).
- Page title gets the prefix `Error: ` while the summary is shown: `Error: Sign in - {portal title}` (business already; staff must
  add it and restore the title when the error clears).
- Staff builds the summary in script into `#signin-messages`. **Move that container above the `h1`** so the DOM order matches.
- **A wrong password is never attributed to a field.** The system does not say whether the email or the password was wrong (and must
  not), so a mismatch has no field link and no `aria-invalid`. An **empty** field is about one field: its list item links to that field,
  the field gets `aria-invalid="true"`, `.field--error`, and `.field-error` text (`_Field`'s markup) wired by `aria-describedby`.
- After a failed attempt: the email stays filled; the password is cleared; focus is on the summary; the next Tab lands on the first
  link or on the email field.
- The submit button is `aria-disabled`, not `disabled`, while posting (W3.2 round 1 item 14 already requires this for business).

### Exact words

Same words on both surfaces. Business-only and staff-only differences are marked.

| Case | List item |
| --- | --- |
| Wrong email or password | `That email address and password do not match. Check them and try again.` |
| Email empty | `Enter your email address.` (link to `#email`) |
| Password empty | `Enter your password.` (link to `#password`) |
| Too many attempts | `There have been too many sign-in attempts. You are not signed in. Wait about {wait}, then try again.` `{wait}`: `WaitWords` (seconds under a minute, minutes beyond). No `Retry-After`: `Wait a few minutes, then try again.` |
| Cannot reach the server (script only) | `We could not reach the server, so you are not signed in. Check your connection and try again.` |
| Our fault | `Something went wrong on our side, and you are not signed in. Try again in a moment. If it keeps happening, contact {Tenant.Name}.` plus the contact line |
| Email not confirmed (business) | `This account's email address has not been confirmed yet. Use the link in your invitation email to finish setting up the account.` (replaces the server's `outcome.Message`; confirm the cause with W4) |
| Two-step not set up (staff) | `Two-step verification is not set up for this account yet. Ask an administrator to set it up, then sign in again.` (existing words kept, trimmed) |
| Wrong verification code (staff) | `That code did not work. Open your authenticator app, wait for a new code, and try again.` (field link to `#code`) |
| Verification timed out (staff) | `Your sign-in timed out. Enter your email and password again.` |
| Session ended (staff, `reason=ended`) | Not an error summary: a `.notice` above the form, `Your session ended, so nothing more was saved. Sign in again to continue.` (existing; same position, same focus treatment as the summary) |

The old business message `Email or password incorrect.` is removed. The old staff message `That email and password don't match...` is replaced
so both say the same thing.

### Forgotten password: the contact line

Under the form, **after** the submit button, a `p.hint` (so it is after the primary action and before the footer):

- Business: `Forgotten your password? Contact {Tenant.Name} for help. {_ContactLine}`
- Staff: `Forgotten your password? Contact your administrator, or {Tenant.Name} support. {_ContactLine}`

Rendered through the same `_ContactLine` as section 1 (so the details never differ between two pages). The line is **always** present, not
only after a failure: a person who has forgotten does not need to fail first. It promises contact and nothing else (see Q1).

### States

| State | Business (`/account/sign-in`) | Staff (`/staff/sign-in`) |
| --- | --- | --- |
| Empty form | h1, lede, form, hint with contact line | same |
| Posting | button `aria-disabled`, text `Signing in…` | same |
| Failed | summary first, focus on it, title `Error: ...` | same |
| Rate limited | summary with wait; form still usable after the wait | same |
| Success | 303 to `next` (portal home) | `location.assign(next)` |
| **JS off** | The whole page is server-rendered and works. | The page already says `Staff sign-in needs JavaScript` and posts read nothing (existing, keep; the one surface that cannot work without script because the password goes to the API, not to a page). The contact line is shown in both modes. |

### Keyboard and announcements

Tab order, failure: summary (focus) -> its field links -> email -> password -> `Sign in` -> contact links. Success: the next page's
title is the announcement. A screen reader hears, on failure, the title `Error: Sign in`, then `There is a problem`, then the list item.
The page never says which field was wrong when it does not know.

### Acceptance

1. Wrong password on both pages renders the same summary text, `There is a problem` as an `h2`, inside `role="group"`, focused, before the `h1`.
2. The document title starts with `Error: ` on both after a failed attempt (staff: restored after the next edit or success).
3. A wrong password produces no `aria-invalid` on either field; an empty password produces `aria-invalid="true"` on `#password` and a summary link to `#password` that focuses it.
4. The text `Email or password incorrect` appears nowhere; `That email address and password do not match` appears on both.
5. The contact line is present on both pages in the **initial** state, with a `mailto:` link to the tenant's `support_email`.
6. A mocked 429 shows `about N minutes` (never `429`, never `retry`); a mocked network failure shows `could not reach the server`; no status code appears in any message.
7. Business page with script off: all of the above except focus movement hold.
8. axe clean on both pages in both states; 320 px no horizontal scroll.

---

## 4. The staff command bar's signed-in name (W8 ux 7)

### Job, user, entry

Any signed-in staff member can see who they are signed in as, and in which role, without opening anything. It matters at demo time
(shared laptops) and for trust (a reviewer who finds Sign out knows whose session it ends). Every staff page: queue, business record,
export.

### What shows

`ShellModel.CommandBar.Account` is already rendered by `_Layout` as `p.account-name` (white, bold, on navy) beside the controls. Today
`SignedInShell()` leaves it null. Set it:

- `{display name}, {Role}`, for example `Rae Reviewer, Reviewer`.
- Roles in words: `staff_admin` -> `Administrator`, `staff_reviewer` -> `Reviewer`, `staff_viewer` -> `Viewer`.
- No display name: the email address in its place (`rae@lakeforest.example, Reviewer`).
- It sits before `Sign out`. It is text, not a link or a menu: there is nothing behind it in v1.

### States

| State | Behaviour |
| --- | --- |
| Signed in | Name and role, as above, on every staff page (the same string on all of them) |
| Signed out (sign-in page) | Shell has no command bar controls; nothing shown (existing) |
| Very long name | Wraps (the `p` rule `overflow-wrap: anywhere` applies); never pushes the bar sideways at 320 px |
| Role changed during a session | Shows the role at the time of the request (it is read per request) |
| JS off | Server-rendered by `_Layout`; works |

### Accessibility

`_Layout` should prefix the text with `<span class="visually-hidden">Signed in as </span>` so a screen reader hears
`Signed in as Rae Reviewer, Reviewer` instead of a bare name (R-F2). Contrast: white on navy is a tokenised pair already. No focus stop is
added (not interactive).

### Acceptance

1. Sign in as each of the three seeded roles; every staff page (`/staff/submissions`, `/staff/businesses/{id}`, `/staff/exports`) contains, in the header, the user's display name and the role word.
2. A user with no display name shows their email.
3. The accessible text of the element starts `Signed in as`.
4. At 320 px with a 60-character name the header does not scroll horizontally.
5. The name is identical on all staff pages for one session.

---

## 5. Exact words: summary

Every string a builder needs, once, so it can be searched for.

- `We need more information from you.`
- `We cannot finish reviewing this application until we have it. Contact {Tenant.Name} and give your reference, {reference}.`
- `Submitted {date}` · `You have not submitted any applications yet.`
- `There is a problem` · `That email address and password do not match. Check them and try again.`
- `Enter your email address.` · `Enter your password.`
- `There have been too many sign-in attempts. You are not signed in. Wait about {wait}, then try again.`
- `We could not reach the server, so you are not signed in. Check your connection and try again.`
- `Something went wrong on our side, and you are not signed in. Try again in a moment. If it keeps happening, contact {Tenant.Name}.`
- `Forgotten your password? Contact {Tenant.Name} for help.` (business) · `Forgotten your password? Contact your administrator, or {Tenant.Name} support.` (staff)
- `Signed in as {display name}, {Role}`

Words not to use: `incorrect`, `invalid`, `failed` (on its own), `error 401/429`, `JSON`, `token`, `Retry-After`, `outbox` (in a business-facing sentence).

## 6. Hand-offs and ordering

- **After W3.2 round 1.** Section 2 touches `_ApplicationList.cshtml`, section 3 touches `SignIn.cshtml` and its model, which round 1 items 10, 12, 14, 15 and 24 also touch. Taking these first would collide.
- Section 4 is independent of W3.2 and can go first (one line in `SignedInShell()` plus the shell prefix).
- Unifying the three hand-rolled error-summary variants across the whole product (W8 ux 10, second half) is **deferred** per the triage; this spec unifies only sign-in.

## 7. Component requests to `frontend-architect`

| # | Request | Why |
| --- | --- | --- |
| **R-F1** | `_ContactLine` partial: tenant email and phone from `TenantView`, built-in fallback `Contact {Tenant.Name} directly.`, optional lead-in sentence. | Used by needs-info, both sign-in pages, the claim dead-link page and the export server-error words. The same logic is now hand-copied in `Claim.cshtml` and in the footer. |
| **R-F2** | `_Layout`: render a visually hidden `Signed in as ` before `bar.Account`. | Section 4. |
| **R-F3** | `_Layout` footer: the lead-in `Questions about this form?` is hard-wired for every public-chrome page, including sign-in, claim and the whole portal, where it is wrong. Make the lead-in a `ViewData` string with the neutral default `Questions?` and let `Register/Form.cshtml` set the current words. | Wrong words on every business page. A golden file (`tests/Portico.Api.Tests/golden/public-form.html`) pins the form footer, so the form must keep its text. |
| R-F4 | `_ErrorSummary` partial for server-rendered pages, markup as in section 3. | Optional. Staff builds the same markup in script by hand. Not required for approval. |

These are shell changes: they need the served e2e suite green and `sme-accessibility` on R-F2/R-F4 (ruling 14.8). They are W9's to
write, but only after this spec set is dispatched; none is needed for the words in sections 1 to 4 to ship (the builder may inline the
markup until the partial exists, without adding a stylesheet).
