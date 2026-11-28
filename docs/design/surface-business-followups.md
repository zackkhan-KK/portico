# Surface spec: business-portal and staff-console follow-ups (W4.3)

> **Supersedes** its own first draft (merged at `5ef0be6`) and reconciles with `surface-business-portal.md` (merged at `83affa16`):
> section 0 says what was kept from each. Sections 1 to 3 are rewritten to **one** wording for the "needs more information" line, the
> date word and sign-in. Section 4 (the staff command bar's name) is unchanged in substance; its shell half is done.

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

## 0. Reconciled with the business-portal spec (27 Nov)

This file and `surface-business-portal.md` (the specs-2 draft, read against the built portal) both specified the same two things in different
words: the "needs more information" line and the sign-in errors. A builder must not be handed two. **Below is the one wording.** Where
this file and the portal spec disagree, this section decides, and the portal spec's rows are marked to point here (D3, D8, D9, G4, G5).

What each side kept:

| Item | Portal spec said (D3, D6, D8, D9) | This file said | **The one answer** |
| --- | --- | --- | --- |
| Needs more information line | "{Tenant name} needs something more from you. Contact them to find out what: {email}, {phone}." (also for declined) | "We need more information from you. We cannot finish reviewing... give your reference" in a `.notice` | **Section 1.** The portal's framing (the tenant needs something, contact them) plus this file's reference, rendered through `_ContactLine`, as a `p.meta` in the row, not a `.notice` |
| Date word | "Submitted on {date}", "Decided on {date}" | "Submitted {date}" | **"Submitted on {date}"** (portal D6; section 2) |
| Mismatch sentence | "That email and password don't match. Check them and try again." (staff's own, built) | "That email address and password do not match..." | **Staff's built sentence**, so flow 3 is untouched (section 3) |
| Error summary markup | Built portal `role="alert"`, no heading; e2e asserts `getByRole('alert')` | `role="group"` with an `h2` | **Keep the built shapes.** The unification is deferred (W8 triage #10); changing the portal's would break a pinned e2e and add a round for no demo gain |
| Forgotten password | "Forgot your password? This site can't reset it. Contact..." (D8); "no reset endpoint" (G4) | "Contact {Tenant} for help." | **Section 3.3.** The reset exists now (gap 25, `surface-password-reset.md` C1). Interim words until it ships; final words after |
| Footer lead-in "Questions about this form?" (portal G5, R-F3 here) | a gap | a request | **Done**, `w9 shell-1`: `ViewData["FooterLeadIn"]`, default `Questions?`. See section 7 |

Open questions from the first draft, closed: Q2 (display name on the session) and Q3 (role at shell build) are W4's, answered in the
`w9-to-w4-staff-account-name` thread; Q4 (contact setting) is settled, `TenantView.SupportEmail` and `SupportPhone` exist; Q1 (can staff
restore a forgotten password) is **answered by gap 25**: yes, a `staff_admin` can send a reset link (`surface-password-reset.md`).

---

## 1. "More information needed" and "declined": the contact line (W8 ux 3)

### Job, user, entry

A business owner whose application is waiting on the tenant, or has been declined, knows who to contact and with what. The owner signs in,
lands on **Your account** (`/account`), and reads it under **Your applications**; the full list is `/account/submissions`. Both render
`_ApplicationList`, so one change covers both. Nothing is emailed when staff request information, so the portal is the only place the
owner learns of it; this spec adds no email.

### The words (one wording, for both pages)

In `_ApplicationList`, for a row whose stored status **key** is `needs_info` or `declined` (never the label: a form may rename it), render a
`<p class="meta">` after the status pill. Use the shared partial for the contact details: `@await Html.PartialAsync("_ContactLine", "{lead-in}")`.

| Stored status | Paragraph |
| --- | --- |
| `needs_info` | `<strong>{Tenant.Name} needs something more from you.</strong> To find out what, give them your reference, {reference}. {_ContactLine}` |
| `needs_info`, no reference (older record) | `<strong>{Tenant.Name} needs something more from you.</strong> To find out what, say which application this is. {_ContactLine}` |
| `declined` | `If you have questions about the decision, give {Tenant.Name} your reference, {reference}. {_ContactLine}` (no reference: `If you have questions about the decision, contact {Tenant.Name}. {_ContactLine}`) |

`_ContactLine` already says, in order and only for what is configured: `Email {mailto} or call {tel}.`, `Email {mailto}.`, `Call {tel}.`, or
`Contact {Tenant.Name} directly.`. With neither configured the sentence reads `... give them your reference, {reference}. Contact {Tenant.Name} directly.`,
which is true and invents nothing. The reviewer's note is internal staff text and is **never** shown (it is also left out of the export): what
is missing is learned by contacting the tenant. Showing it would be a new feature (a message to the applicant) and belongs in `docs/NOTES.md`.

Not a `.notice` and not a live region: nothing changes while the owner reads. The paragraph is part of the row's own text, so a screen reader
reads it with its application: reference, form, `Submitted on {date}`, the status, then this.

### States

| State | Behaviour |
| --- | --- |
| Populated | As above. The status pill still shows the form's own word ("More information needed", "Closed", or the default) |
| Contact not configured | `Contact {Tenant.Name} directly.` (a tenant-setup defect, but the owner still gets a true sentence) |
| Any other status | No paragraph |
| Loading, empty, error | Unchanged from `Index.cshtml` (server-rendered; no loading state) |
| JS off | Identical: server-rendered |

Primary action: the contact link. There is no button; the portal cannot receive an answer.

### Assertions

1. Move an application to `needs_info` as staff; as the owner `/account` and `/account/submissions` each show `{Tenant.Name} needs something more from you.` and the reference, once for that row only.
2. The paragraph contains a `mailto:` link to the tenant's `support_email` and, when set, a `tel:` link to `support_phone`.
3. A tenant with neither shows `Contact {Tenant.Name} directly.` and no `mailto:` or `tel:` link.
4. A form that renames the label still shows the paragraph (keyed on status, not label).
5. `declined` shows the declined sentence; `submitted`, `in_review` and `accepted` show none.
6. axe clean; 320 px, no horizontal scroll.

---

## 2. One word for the submitted date (W8 ux 10)

**Submitted.** Settled in the portal spec (D6) and kept: it is the staff console's word and the public form's button. The forms read
`Submitted on {date}` and `Decided on {date}` inside `<time datetime>`; the empty state reads `You have not submitted any applications yet.
When you do, they are listed here with where each one stands.` The portal's `MMMM d, yyyy` format stays. A test fails on the word `Sent`
followed by a date in the portal pages. When the form's own status word is the default **Submitted**, the row reads "Submitted ... Submitted on
{date}" (where it stands, then what you did); accepted. `surface-business-portal.md` D6 is the full row list.

---

## 3. One sign-in error pattern for business and staff, and the forgotten-password line (W8 ux 9)

### 3.1 The pattern

Both pages keep the **shape they have**. The portal's is `div#error-summary.error-summary[role=alert][tabindex=-1]`, first in `main`, with
focus moved to it by `portico.js`, the title prefixed `Error: ` (built). Staff's is the same class built in script into `#signin-messages`,
focused, with a "Go to {field}" link where it is about one field (built). This spec does **not** unify the markup (W8 triage #10, deferred
past the demo) and does not ask for `role="group"` with a heading on either. What it unifies is **the words and what is attributed to a field**:

- An **empty** field is about that field: its message names it, the field gets `aria-invalid="true"` and the shared `.field-error`.
- A **mismatch** is one sentence for an unknown email, a wrong password, and a locked or suspended account (the page must not reveal which,
  and the f2 e2e compares the texts). **Business:** no field is marked. **Staff** (built): marks the password field. Marking a field when the
  server does not know which was wrong is not strictly true; it is left alone because flow 3 is on main and passing, and noted for after the
  demo (DELTA S1, optional, W4).
- After a failure the email stays filled, the password is cleared, and focus is on the summary.
- The button is `aria-disabled`, never `disabled`, while posting; busy label `Signing in…`.

### 3.2 The words, one table, both pages

| Case | Message |
| --- | --- |
| Email empty | `Enter your email address.` (links to `#email`) |
| Password empty | `Enter your password.` (links to `#password`) |
| Mismatch (including locked and suspended) | `That email and password don't match. Check them and try again.` |
| Too many attempts | `Too many sign-in attempts. You are not signed in. Wait {wait}, then try again.` `{wait}` is `WaitWords` (seconds under a minute, minutes beyond); with no `Retry-After`: `Wait a few minutes, then try again.` |
| Cannot reach the server (script only) | `We couldn't reach the server. You are not signed in. Check your connection and try again.` |
| Our fault | `Something went wrong on our side. You are not signed in. Try again in a moment; if it keeps happening, contact {Tenant.Name}.` (business); `...contact your administrator.` (staff, built) |
| Email not confirmed (business, not reachable in v1) | `This account isn't ready to sign in yet. Contact {Tenant.Name}.` |
| Two-step not set up, wrong or timed-out code, session ended (staff only) | Unchanged, as built |

These are the words staff already uses (`Assets/staff.js`), taken to the portal (portal D9). The old business sentence `Email or password is
incorrect.` is retired. Staff changes only where it differs, which is nowhere in this table.

### 3.3 The forgotten-password line

Under the **Sign in** button, always shown (a person who has forgotten does not need to fail first), a `<p id="forgot-password">`, through `_ContactLine`.

| When | Business sign-in | Staff sign-in |
| --- | --- | --- |
| **Interim**, until the gap 25 reset ships | `Forgot your password? This site can't reset it yourself. Contact {Tenant.Name} and say which business you own.` then `_ContactLine` (portal D8) | `Forgot your password? Contact your administrator, or {Tenant.Name} support.` then `_ContactLine` |
| **Final**, when the staff-assisted reset ships (`surface-password-reset.md` C1) | `Forgot your password? Ask {Tenant.Name} to send you a reset link, then open the link in the email.` then `_ContactLine` | unchanged (staff password reset is not in gap 25) |

Both business versions promise contact and nothing else. Whoever builds the reset changes the business line in the same commit that makes
the reset reachable; until then the interim text is the true one. The portal spec's G4 (the route ends at a person with no tool) is closed by gap 25.

After a mismatch failure the summary gains a second item, business page only: `Forgot your password? <a href="#forgot-password">Find out how to get help.</a>` (it links to the paragraph above; not shown on a rate-limit or server error).

### 3.4 States

| State | Business (`/account/sign-in`) | Staff (`/staff/sign-in`) |
| --- | --- | --- |
| Empty form | h1, lede, form, the forgotten line, contact details | same |
| Posting | button `aria-disabled`, `Signing in…` | same |
| Failed | summary first, focus on it, title `Error: Sign in`, email kept | same (title restored on the next edit) |
| Rate limited | summary with the wait | same |
| Success | 303 to `next` | `location.assign(next)` |
| JS off | server-rendered, fully works | already says `Staff sign-in needs JavaScript` (kept: the password goes to the API) |

The staff session-ended notice and the business `unsaved` and `signed-out` notices (portal D12) are separate and unchanged.

### 3.5 Keyboard and announcements

Failure: summary (focus) -> its field links -> email -> password -> `Sign in` -> the forgotten line's links. A screen reader hears the title
`Error: Sign in`, then the summary, then the first item. A mismatch is never attributed to a field it does not know.

### 3.6 Assertions

1. A wrong password on both pages renders `That email and password don't match. Check them and try again.`; the business summary has `role="alert"`, is first in `main` and is focused.
2. An unknown email and a wrong password render the **same** text (the existing f2 comparison still passes).
3. The title starts `Error: ` on both after a failure.
4. An empty password produces `aria-invalid="true"` on `#password` and a summary link to it; a business mismatch produces no `aria-invalid`.
5. `Email or password is incorrect` appears nowhere.
6. The forgotten line is present on the **initial** page on both, with a `mailto:` link to the tenant's `support_email` when set.
7. A mocked 429 shows `Wait about N minutes`-style words, never `429`; a network failure shows `couldn't reach the server`; no status code in any message.
8. axe clean on both pages in both states; 320 px, no horizontal scroll.

| ID | Kind | Change |
| --- | --- | --- |
| S1 | DELTA, optional, after the demo | Staff mismatch: stop marking the password field `aria-invalid` and link to it (it may be the email). One change in `Assets/staff.js`. |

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

`_Layout` prefixes the text (done, R-F2) with `<span class="visually-hidden">Signed in as </span>` so a screen reader hears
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

- `{Tenant.Name} needs something more from you.` · `To find out what, give them your reference, {reference}.` · `To find out what, say which application this is.`
- `If you have questions about the decision, give {Tenant.Name} your reference, {reference}.` · `If you have questions about the decision, contact {Tenant.Name}.`
- `Submitted on {date}` · `Decided on {date}` · `You have not submitted any applications yet.`
- `That email and password don't match. Check them and try again.`
- `Enter your email address.` · `Enter your password.`
- `Too many sign-in attempts. You are not signed in. Wait {wait}, then try again.`
- `We couldn't reach the server. You are not signed in. Check your connection and try again.`
- `Something went wrong on our side. You are not signed in. Try again in a moment; if it keeps happening, contact {Tenant.Name}.`
- Forgotten password: section 3.3 (interim and final).
- `Signed in as {display name}, {Role}`

Words not to use: `incorrect`, `invalid`, `failed` (on its own), `error 401/429`, `JSON`, `token`, `Retry-After`, `outbox` (in a business-facing sentence).

## 6. Hand-offs and ordering

- **After W3.2 merges** (it is approved and merge-ready; integration plan records these as the post-integration slice W3.3 and W4.3). Section 1 touches `_ApplicationList.cshtml`, section 2 the same file, section 3 `SignIn.cshtml` and its model.
- Section 4 is independent of W3.2: one change in `StaffPageModel.SignedInShell()`; the shell half is on main.
- Unifying the hand-rolled error-summary variants across the product (W8 ux 10, second half) is **deferred** per the triage; this spec unifies sign-in's words only.
- Section 3.3's final business line is changed by whoever builds gap 25, in the commit that makes the reset reachable.

## 7. Component requests to `frontend-architect`

| # | Request | Status |
| --- | --- | --- |
| R-F1 | `_ContactLine` partial | **Done**, on main (`Pages/Shared/_ContactLine.cshtml`, `w9 shell-1`, tests in `SharedShellComponentsTests`). Takes an optional lead-in string; always pass the model: `@await Html.PartialAsync("_ContactLine", (string?)null)` |
| R-F2 | `_Layout`: hidden `Signed in as ` before the account name | **Done**, on main (`w9 shell-1`). Does nothing until `SignedInShell()` passes a name (section 4) |
| R-F3 | Footer lead-in from the page | **Done**, on main (`w9 shell-1`): `ViewData["FooterLeadIn"]`, neutral default `Questions?`; the registration form keeps `Questions about this form?`. Closes portal G5 |
| R-F4 | `_ErrorSummary` partial | **Withdrawn.** It existed to unify the markup, which is deferred (section 3.1). Not needed |
