# Surface spec: the business portal (sign-in, account, record, applications)

> **Reconciled** with `surface-business-followups.md` (27 Nov, `w9/specs-3`), which now holds the **one wording** for the contact line under
> "needs more information" and "declined", the date word and sign-in. Where this file differs, that file decides, and these rows are marked:
> **D3** (words now in followups section 1: the tenant needs something more, plus the reference, through `_ContactLine`, as `p.meta`),
> **D8** (the forgotten-password line has interim and final words, followups 3.3), **G4** (closed by gap 25, the staff-assisted reset) and
> **G5** (done, `w9 shell-1`: `ViewData["FooterLeadIn"]`). D6 (`Submitted on {date}`), D9 (staff's mismatch sentence, kept as the one wording) and
> everything else here stand unchanged.

Structural half (ux-designer), then the visual half (ui-designer), merged by design-lead, 27 Nov.
Status: READY for dispatch. No code written. Visual delta ids carry a `V-` prefix; `R` ids are requests to frontend-architect.

Flow: **F2** (claim and update), the owner's half, steps 8 to 12 and the return visit in `surface-flow2-journey.md`.
The claim page has its own spec (`surface-claim-invite.md`, Part B).

Job. A business owner signs in, sees the businesses and applications on their account, corrects the contact and address
details of a business, and can leave. Nothing else lives here.

Baseline: branch `w3.2` at `09c7491e`. `Pages/` = `src/Portico.Api/Pages/`, `Web/` = `src/Portico.Api/Web/`,
`Assets/` = `src/Portico.Api/Web/Assets/`. BUILT = on w3.2, the conformance reference. DELTA = not built. GAP = found here.

## 1. Information architecture

| Page | URL | Named entry point | Exit |
| --- | --- | --- | --- |
| Sign in | `/account/sign-in` | Any `/account/*` page when signed out redirects here with `?next=` (`Web/BusinessUi.cs:149`); link **Sign in** on the claim page; redirect after **Sign out** | Button **Sign in**, 303 to `next` (a path under `/account` only, `SafeNext` `:156`) |
| Your account | `/account` | Redirect after sign-in and after a claim; nav link **Your businesses** | **Edit details** per business; **See all your applications** |
| Business details | `/account/records/{id}` | **Edit details** on `/account` | **Save changes**, **Cancel** (to `/account`) |
| Your applications | `/account/submissions` | Nav link **Your applications**; **See all your applications** on the home page | **Show more applications**; nav |
| Sign out | `POST /account/sign-out` | Button **Sign out** in the nav on every signed-in page | 303 to `/account/sign-in` (a GET gives 405, `Pages/Account/SignOut.cshtml.cs:14`) |

Navigation on every signed-in page is `_AccountHeader` (`Pages/Account/_AccountHeader.cshtml`): `nav aria-label="Account"`
with **Your businesses**, **Your applications** (`aria-current="page"` on the current one) and the **Sign out** form. It is not
the shared rail: the rail marks current by path prefix and every portal path starts `/account` (`Web/ShellModel.cs:16`,
`_Layout.cshtml:92`), so a rail would mark all items. That is the reference; do not "fix" it into the rail.
The command bar names who is signed in (`CommandBarModel.Account = email`, `Web/BusinessUi.cs:137`).
The **claim page** does not carry the nav today (D5b in the claim spec adds it in the signed-in state).

The shared footer with the tenant's contact line is **not** drawn on any signed-in portal page (`_Layout.cshtml:108`: footer only when
there is no shell). It is drawn on sign-in and claim. This is why DELTA D3 and D4 put contact lines in the page body.

## 2. Words for an application's status

The status the applicant reads is the **form's own word** for each stored status (`Features/Staff/FormStatuses.cs`), never
the stored value. A form that names none gets the plain default. The stored value (`submitted`, `needs_info`, ...) never reaches
the screen.

| Stored status (never shown) | Default word | Registration form, seeded now | Home occupancy form, seeded now | Home occupancy, after W2.5 (decision 1) | What the row adds |
| --- | --- | --- | --- | --- | --- |
| submitted | Submitted | Received | Received | Received | nothing |
| in_review | In review | In review | In review | In review | nothing |
| needs_info | Needs more information | More information needed | More information needed | More information needed | **Contact line (D3)** |
| accepted | Accepted | Registered | Certified — letter issued | **Certified** | "Decided on {date}" |
| declined | Declined | Closed | Closed | Closed | "Decided on {date}" and **contact line (D3)** |

Source: `db/seed/001_lakeforest.sql:47-52` and `:84-89`. The letter wording is decision 1 of
`docs/reviews/supervisor-decisions-2026-11-27.md`; W2.5 owns the relabel. A tenant's own word wins; this table is what the
demo tenant shows.

The staff queue's filter and the applicant's row can disagree for the same status ("Needs more information" in the filter,
"More information needed" in the row). The filter's own labels are flow 3 and are not respecified here; noted in the flow spec.

**ux 10: one word for the date.** The word is **Submitted**. It matches the public form's button **Submit**
(`Pages/Register/Form.cshtml:86`) and the staff console's fact **Submitted** (`Assets/staff.js:903`). **Sent** is retired
for applications. (Invitations are still "sent" or "made" in the staff words; that is a different thing.)

| ID | Kind | Change | Answers |
| --- | --- | --- | --- |
| D6 | DELTA | `_ApplicationList.cshtml:8` "Sent {date}" becomes "Submitted on {date}"; `:11` "Decided {date}" becomes "Decided on {date}"; `Index.cshtml:41` and `Submissions.cshtml:20` "You have not sent any applications yet" become "You have not submitted any applications yet". Pinned by a test that fails on the word "Sent" in portal pages. When the form's own word is the default **Submitted**, the row reads "Submitted ... Submitted on {date}"; that is accepted: the first is where it stands, the second is what you did. | W8 ux 10 |

## 3. Sign in: `/account/sign-in`

Public chrome (header with the organisation, footer with the tenant's contact line). Works with JavaScript off. The page
sets `Referrer-Policy: no-referrer` because `?next=` can carry a claim link (`Pages/Account/SignIn.cshtml.cs:22`).

### 3.1 Layout and words

| Part | Words | Built |
| --- | --- | --- |
| Title and h1 | "Sign in" / "Sign in to your business account" | BUILT `SignIn.cshtml:5,17` |
| Lede | "Use the email address and password for your business account. If you have been sent an invitation, open the link in that email instead: it sets your password." | BUILT `:18`. **DELTA D10** below |
| Fields | **Email** (`type=email`, `autocomplete="username"`), **Password** (`autocomplete="current-password"`), both required | BUILT `:22-29` |
| Button | **Sign in**; busy "Signing in…" | BUILT `:30` |
| Forgotten password (interim; final words in followups 3.3) | Paragraph under the button: "Forgot your password? This site can't reset it. Contact {Tenant name} at {support email} or {support phone} and say which business you own." With neither set: "Contact {Tenant name} and say which business you own." | **DELTA D8** |

### 3.2 States

| State | What the page shows | Focus and announcement | Built |
| --- | --- | --- | --- |
| Empty form | As 3.1 | Top of page, skip link first | BUILT |
| Empty email and or password | Title "Error: Sign in". Summary, one link per empty field: "Email: Enter your email address." and or "Password: Enter your password." Inline `.field-error` under each; `aria-invalid="true"` | Summary focused; link moves to the field | **DELTA D9** (today an empty form gets the wrong-credentials sentence, because the server treats an empty email as a failed sign-in, `Features/Auth/BusinessAuthEndpoints.cs:93`) |
| Email and password do not match | Title "Error: Sign in". Summary: "That email and password don't match. Check them and try again." Email kept, password cleared | Summary focused (the portal pattern); the e2e asserts `getByRole('alert')` | BUILT with words "Email or password is incorrect." (`.cs:43`); **DELTA D9** changes the sentence to staff's (`Assets/staff.js:257`) |
| Account locked or suspended | Exactly the same sentence and page as the row above. It must not say "locked": that would tell a stranger which emails have accounts | Same | BUILT, by design (`BusinessAuthEndpoints.cs:9`). The forgotten-password paragraph (D8) is the owner's route |
| Email not confirmed | The API's message (`.cs:44`) | Same | BUILT. Not reachable in v1: accounts are made only by a claim, which confirms the mailbox. Words if reached: "This account isn't ready to sign in yet. Contact {Tenant name}." |
| Too many attempts (429) | Summary: "Too many sign-in attempts. You are not signed in. Wait {n seconds or minutes}, then try again." Form stays; status 429 and Retry-After | Summary focused | BUILT `.cs:45-47` without "You are not signed in" (staff's wording has it); **DELTA D9** |
| Server fault | Summary: "Something went wrong on our side. You are not signed in. Try again in a moment; if it keeps happening, contact {Tenant name}." | Summary focused | BUILT `.cs:48` as "We couldn't sign you in. Nothing was changed. Try again."; **DELTA D9** |
| Post too large | Standalone "too large" page | | BUILT; **DELTA D11** |
| Double submit | Button `aria-disabled`, label "Signing in…", second submit blocked | Focus stays on the button | BUILT (`data-once`, `Assets/portico.js:11-26`) |
| Arrived after an unsaved edit ran out of session | Notice above the form: "Your session ended before that was saved. Sign in, then make the change again." | `#form-notice` focused | **DELTA D12** |
| Arrived after **Sign out** | Notice: "You have signed out." | `#form-notice` focused | **DELTA D12** |

| ID | Kind | Change | Answers |
| --- | --- | --- | --- |
| D8 | DELTA, **words in followups 3.3** | The forgotten-password paragraph. There is **no reset endpoint**, so the words say only that the site cannot do it and who can be asked. No link to a reset page, no "we will email you". The support email and phone come from `TenantView.SupportEmail` and `SupportPhone` (`Web/TenantView.cs:19`); the phone is a `tel:` link when it parses (`SupportPhoneHref`). | W8 ux 9 |
| D9 | DELTA | Sign-in errors as specific as staff's: empty-field messages naming the field, the "don't match" sentence, and "You are not signed in" on the 429 and the fault. Staff's wording is `Assets/staff.js:235-261`. The mismatch stays ONE sentence for unknown email, wrong password, locked and suspended; the existing test `f2-claim-and-update.spec.ts:132-141` that compares the two texts must still pass. `business-portal.spec.ts:29` asserts the old sentence and changes with this. | W8 ux 9 |
| D10 | DELTA | Lede: "...open the invitation link you were given instead: it sets your password." The mailer may be the outbox, so "in that email" is not always true (same reason as W8 ux 2). Same change in `Index.cshtml:20`. | W8 ux 2 follow-through |
| D11 | DELTA | `Web/RequestTooLargeGuard.cs:63` says "remove or shrink the largest files". The portal takes no files. The guard takes a flag for forms with no uploads: "Nothing was saved. The most we can accept in one go is 16 KB, and what you sent was bigger. Go back, shorten what you typed, and send it again." | Found here |
| D12 | DELTA | `ToSignIn` for a **post** (`Web/BusinessUi.cs:149`) adds `reason=unsaved`; sign-out redirects with `reason=signed-out`. The sign-in page shows the notice above. A plain signed-out visit shows nothing (it would be untrue to say a session ended). A POST that loses its session today drops what the owner typed with no word. | Found here |
| G4 | **GAP, closed by gap 25** (`surface-password-reset.md`) | The forgotten-password route ends at a person who has no tool. Staff can send an invitation only to an **unclaimed** business (`Pages/Staff/Business.cshtml.cs:72`: "This business has already claimed its record."), and nothing else resets a password. D8 is honest, but the tenant's answer to "I forgot" is manual until a decision is made. The supervisor should name who does what for the demo. No reset flow is specced (out of bounds). |
| G5 | **GAP, done** (`w9 shell-1`, `ViewData["FooterLeadIn"]`) | The public footer reads "Questions about this form?" (`_Layout.cshtml:115`) on the sign-in and claim pages, where it is not a form. A request to the shell owner: the lead-in comes from the page (`ViewData["FooterLead"]`), default unchanged. |

### 3.3 Keyboard and screen reader

Tab order: skip link, **Email**, **Password**, **Sign in**, the contact links in D8's paragraph, the footer's links. After a failed
post focus is on `#error-summary` (first in `<main>`, so first with no script too). A summary link focuses its field. The title
starts "Error: " whenever the summary is shown. The password is never echoed. The email keeps its value so the owner changes one
box. The h1 is the one heading; the summary is not a heading.

## 4. Your account: `/account`

h1 "Your account". Lede: "Signed in as **{email}**." Two cards.

| Card | State | Words | Built |
| --- | --- | --- | --- |
| **Your businesses** | Populated | One item per business: legal name, then link **Edit details** with `aria-label="Edit details for {name}"` (the visible text is contained in the name) | BUILT `Index.cshtml:25-33` |
| | Empty | "There is no business on this account yet." "If {Tenant name} invited you to claim a business, open the invitation link you were given. It adds the business here." | BUILT `:18-21`; wording **D10** |
| **Your applications** | Populated | The five latest through `_ApplicationList` (section 6); if there are more, link **See all your applications** | BUILT |
| | Empty | "You have not submitted any applications yet. When you do, they are listed here with where each one stands." | BUILT, wording **D6** |
| Whole page | Just claimed | Notice `#form-notice`: "{Business name} is now on your account." | **DELTA D4** (flow spec) |
| | Server fault | G2 (flow spec) | GAP |
| | Loading | None (server-rendered) | BUILT |

Tab order: skip link, nav (**Your businesses**, **Your applications**, **Sign out**), **Edit details** links, then the application
list, **See all your applications**. Title "Your account - {Portal title}".

## 5. Business details: `/account/records/{id}`

One page shows the record and edits it. Works with JavaScript off. Saving is post, redirect, get (`Pages/Account/Record.cshtml.cs`).

### 5.1 Layout

1. Account nav (current: **Your businesses**).
2. `#form-notice` (saved) or `#error-summary` (refused), whichever applies; only one is shown.
3. h1. **DELTA D7**: "Details for {Legal name}" (today "Your business details", `Record.cshtml:44`, which does not say which business when an account holds two). Title the same.
4. Read-only `dl.facts`: the fields that cannot be changed here (legal name, contact email), "Not given" when blank (`:45-51`).
5. Hint: "To change the name or the email address on record, contact {Tenant name}: those are checked before they change." (`:52`). **DELTA D13**: add the contact links here, since the footer is not drawn on this page: "...contact {Tenant name}: {email}, {phone}."
6. Form: `fieldset` with legend "Contact and address", hint "All of these are optional. Clear a box and save to remove what is there." (`:57-59`), then the nine editable fields in schema order, each with a visible `<label>` from the tenant's form, `maxlength` from the allow-list, `autocomplete` for name, tel, url, address-line1, address-line2, address-level2, address-level1, postal-code (`Record.cshtml.cs:37-48`).
7. Buttons: **Save changes** (busy "Saving…"), link **Cancel** to `/account`.

The nine fields and their limits (`Features/Business/BusinessRecordsEndpoints.cs:46-57`): dba 200, contact name 200, contact phone 40, website 300,
street 200, suite or unit 200, city 100, state 50, ZIP 20. Contact email and legal name are read-only (W3 contract: email is the claim binding).

### 5.2 States

| State | Page shows | Focus | Built |
| --- | --- | --- | --- |
| Populated, unchanged | As 5.1 | Top of page | BUILT |
| **Saved** | 303 to `?saved=1`. `<p id="form-notice" class="notice" tabindex="-1">Your changes are saved.</p>` above the h1; the form shows the new values | `#form-notice` focused by `portico.js` | BUILT `:23-26`, e2e `business-portal.spec.ts:53-54` |
| **Invalid value** | Title "Error: ...". Summary: "Some of what you entered is not valid, so nothing was saved." and one link per problem: "{Field label}: {message}". Inline message under each bad field, `aria-invalid`, `aria-describedby`. What was typed is kept. Status 400 | Summary focused | BUILT `:28-43` |
| Messages | Too long: "Use at most {n} characters." Control characters: "Use plain text, on one line." Website: "Enter a web address that starts with http:// or https://." Phone: "Enter a phone number, for example (555) 010-0100." | | BUILT `BusinessRecordsEndpoints.cs:285-296` |
| **Changed meanwhile** (stale, 412) | Summary text: "Your record changed since you opened it, so nothing was saved. What you typed is still in the boxes. Check it against the current details, then save again." The form now carries the current version | Summary focused | BUILT `.cs:125` |
| **Double submit** | Button `aria-disabled` with "Saving…". If the server still sees the same version and the same values, it answers "Your changes are saved." never "nothing was saved" | Notice focused | BUILT `.cs:120-123` (W3.2 item 9) |
| **Saving too fast** (429) | "You are saving faster than this page allows. Wait {n}, then try again. What you typed is still in the boxes. Nothing was saved." | Summary focused | BUILT `.cs:78` |
| Out-of-date form | "This page is out of date, so nothing was saved. Reload it and make your change again." | Summary focused | BUILT `.cs:129` |
| **Not found** | Title and h1 "Record not found". "There is no such business on your account. It may have been removed, or the link may be wrong." Button **Back to your businesses**. Identical for a record that is another account's and one that does not exist | Top of page | BUILT `:13-18`, test `business-portal.spec.ts:94-103` |
| Session ended mid-edit | Redirect to sign-in with the notice of D12 | | **DELTA D12** |
| Too large | D11 | | BUILT; D11 |
| Server fault | G2 | | GAP |
| Loading | None | | BUILT |

| ID | Kind | Change |
| --- | --- | --- |
| D7 | DELTA | h1 and title "Details for {Legal name}". |
| D13 | DELTA | The "contact {Tenant name}" hint carries the tenant's email and phone links (section 1 explains why). |
| D14 | DELTA | The "Contact and address" fieldset gets `aria-describedby` pointing at its hint, so a screen reader reads "All of these are optional..." with the group, not only by browsing. Today the hint is an unconnected `<p>`. |

### 5.3 Keyboard and screen reader

Tab order: skip link, nav (**Your businesses**, **Your applications**, **Sign out**), summary links when present, the nine fields in
order, **Save changes**, **Cancel**. After a save focus is on the notice, which is read as "Your changes are saved."; the next Tab
reaches the nav, then the first field. After a refusal focus is on the summary; each link jumps to its field. Read-only facts are a
`dl`, so a screen reader reads each name with its value. Do not use `disabled` or `readonly` inputs for the protected fields: they are
not in the form at all (`business-portal.spec.ts:48` asserts there is no input named `contact_email` or `legal_name`).

## 6. Your applications: `/account/submissions`

h1 "Your applications". Lede: "Newest first. Each one shows where it stands now." 50 at a time.

Each row (`Pages/Account/_ApplicationList.cshtml`, an ordered list):

1. Reference, or "No reference" (`:6`).
2. Form title.
3. "Submitted on {date}" (D6) in `<time datetime>`.
4. "Decided on {date}" only when the application has been decided (stored accepted or declined; `reviewed_at` is set only then, `Features/Staff/StaffSubmissionsEndpoints.cs:15-17`).
5. The status word from section 2.
6. **DELTA D3**: for "needs more information" and "declined", the contact line.

| ID | Kind | Change | Answers |
| --- | --- | --- | --- |
| D3 | DELTA, **words in followups section 1** | The contact line. Needs more information: "{Tenant name} needs something more from you. Contact them to find out what: {email}, {phone}." Declined: "If you have questions about the decision, contact {Tenant name}: {email}, {phone}." Email is `mailto:`, phone is `tel:`; each link's name is the address or number itself. No contact set: "Contact {Tenant name} to find out more." The staff note is internal and is never shown here (W3 contract endpoint 3). The line is part of the row's text so a screen reader reads it with its application. | W8 ux 3 (dependency met: the tenant setting exists, `db/seed/001_lakeforest.sql:8`) |
| D15 | DELTA | The status in a row is announced with its meaning: `<span class="status"><span class="visually-hidden">Status: </span>{word}</span>`. Today it is read as a bare word at the end of the row (`:13`). |

| State | Page shows | Built |
| --- | --- | --- |
| Populated | The list; if more exist, button-style link **Show more applications** (`?cursor=`) | BUILT |
| Empty | "You have not submitted any applications yet. When you do, they are listed here with where each one stands." (a migrated business that never applied lands here, and that is true) | BUILT, wording D6 |
| Bad cursor | `role=alert`: "That link to more applications is not valid. It may have been copied wrongly." Button **Start again from the newest**. Status 400 | BUILT `Submissions.cshtml:11-17` |
| Over-length, duplicate | None: read-only | BUILT |
| Loading, server fault | None; G2 | BUILT, GAP |

Tab order: skip link, nav, any contact links in rows (D3), **Show more applications**. A row is not a link: there is no application
detail page for an applicant, by design. No filter, no search, no export.

## 7. Components

Existing names: `.card`, `.card--narrow`, `.stack`, `dl.facts`, `.notice`, `.error-summary`, `.state`, `.hint`, `.lede`, `.actions`,
`.page-actions`, `.button`, `.button--secondary`, `.field`, `.field--error`, `.field-error`, `.status` (`Assets/portico.css`,
`Assets/business.css`); partials `_AccountHeader`, `_ApplicationList`. **New, requested:** a contact-line partial (email link,
phone link, name-only fallback) shared by D3, D8, D13, the claim page's dead-link state and D5b; a `FooterLead` hook (G5).

## 8. Tests that change with this spec

`business-portal.spec.ts:29` (sentence of D9); every assertion on "Sent" or "not sent any" (none found in `tests/`; the
dotnet tests did not pin them either); new: D9 empty-field summary, D8 paragraph with a `mailto:` link, D3 line on a
needs-more-information fixture (a `needs_info` and a `declined` submission owned by the e2e owner account), D12 notices, D7 title.
The 320 px and axe checks already run on these pages and must keep running on the new states.

---

# Visual half

Pairs with `business-portal` (ux-designer). Surfaces: `/account/sign-in`, `/account` (home), `/account/records/{id}`,
`/account/submissions`, and the sign-out control. Built on w3.2 (`Pages/Account/*`, `business.css`). The portal is a **document for one
person**, not a tool: low density, one column, a measure a person can read. The staff console is the tool and keeps its density.
Solid surfaces throughout; no new token; no glass. Tenant colour replaces `accent` only where BrandPalette passes it (DESIGN-DIRECTION
section 4 as amended by supervisor decision 5): every accent use below is text or an outline on surface or base, which is what that check covers.

### 1. Type scale and spacing applied (names the values in `portico.css`)

| Role | Value | Used for |
| --- | --- | --- |
| Page title | 1.75 rem / 700 / 1.25 | `h1` on every screen |
| Card and section heading | 1.25 rem / 700 | `h2` in cards; **record form legend (change: it is 1.0625 rem today, the same as body, so the form's section reads as a label)** |
| Body | 1.0625 rem / 1.55 | paragraphs, field values |
| Meta | 0.9375 rem, muted | dates, form title, hints |
| Pill | 0.8125 rem / 600 | `.status` |
| Rhythm | 0.5 / 0.75 / 1 / 1.25 / 1.5 / 2 rem | row padding 0.75; card padding 1 and 1.25; card gap 1.25; section gap 1.75 (record form, change from 1.25) |
| Measure | `main` capped at **60 rem**, centred (R7). Forms 36 rem; narrow cards 28 rem | today the signed-in pages have no cap |

### 2. Hierarchy, one primary action per screen

| Screen | Primary | Secondary (outlined, `button--secondary`, needs R1) | Tertiary |
| --- | --- | --- | --- |
| Sign-in | Sign in | none | "Forgotten your password?" plain link under the card (W8 #9) |
| Home | none: a hub whose actions are links ("Edit details", "See all your applications") | Sign out | |
| Record | Save changes | Sign out | Cancel (plain link beside Save) |
| Applications | none | Show more applications; Sign out | |

Sign out is always the same outlined button at the right end of the portal nav. It is a POST form (no JavaScript needed). Today, because
of the cascade defect (R1), it is a filled cobalt button and is the loudest thing on three of the four pages.

### 3. The portal nav

`_AccountHeader`: two destinations and Sign out. Current place is shown by **bold type and a 3px accent bar under it** (not colour alone;
bar accent 8.44:1 on surface and 7.72:1 on base). Make the two links use the rail's own classes (`rail-link`, R6) so the portal and the
staff console read as one product: ink text, no underline, bar on the current one, underline on hover. At 320 px the links wrap onto two lines and
Sign out drops to its own right-aligned row; that is fine and rendered. Not the shell's rail: the rail marks current by path prefix and every
portal path starts `/account`.

### 4. Applicant status (WCAG 1.4.1)

The word is the meaning; a glyph and a shape repeat it. Merge note (design-lead): the WORD is section 2's (the form's own); this table fixes only the treatment. Keyed by the stored status, so a form can rename its word without changing the look.
CSS is R3 (in `export.ui.md` section 4; the same six modifiers serve the export list).

| Stored status | Default word (the form's own word replaces it: section 2 governs words) | Modifier | Glyph | Shape | Contrast |
| --- | --- | --- | --- | --- | --- |
| `submitted` | Submitted | `status--wait` | open circle | dashed 1px ink outline | ink on surface 16.52:1 |
| `in_review` | In review | `status--active` | filled circle | solid 1px ink outline | 16.52:1 |
| `needs_info` | Needs more information | `status--action` | `!` | **filled** ink pill, surface text | 16.52:1 |
| `accepted` | Accepted (demo tenant: **Registered**; home occupancy **Certified** after W2.5, never "letter issued": decision 1) | `status--done` | check mark | solid 2px accent outline | accent on surface 8.44:1; tenant #115c47 7.94:1 |
| `declined` | Declined | `status--ended` | en dash | solid 1px `border` outline, muted text | text 7.69:1; outline 4.97:1 |

The pill sits **top right of its row** at 40 rem and above (aligned with the reference number, so the column of statuses scans), and under the
dates below 40 rem. A hidden "Status: " precedes the word for screen readers (V-D3). "Needs more information" is the one status that asks
something of the owner, so it is the one filled pill. Until W4.3 gives it a contact route, the word is a dead end: that is a content gap,
not a styling one (W8 #3).

### 5. States

| State | Visual | Component | Verdict |
| --- | --- | --- | --- |
| Loading | none: every page is server-rendered and every action is post-redirect-get | | nothing to draw |
| Empty, businesses | one or two sentences saying what goes here and how it gets here ("open the link in the invitation"), **flat inside the card** (no dashed box in a box) | `.state` inside `.card` | box in box today **(rendered)**; fix `.card > .state` (R7) |
| Empty, applications | same | same | same |
| Populated | ruled rows, 0.75 rem padding, top rule `border`; ref 700; meta lines muted; pill | `.apps`, `.businesses` | built; two-column row (R7) |
| Partial | `MoreApplications`: "See all your applications" link; `NextCursor`: secondary "Show more applications"; missing values "Not given" (make them `dd.meta`, V-D1) | | built |
| Error summary | above the `h1`: 3px error border, error-surface fill, links named "Label: message", ring error on focus | `.error-summary` | built |
| Field error | 2px error border, error-surface fill, bold error text under the field, `aria-invalid`, hidden "Error: " prefix (V-D4) | `.field--error`, `.field-error` | prefix missing |
| Stale record (412) | the summary opens "Your record changed since you opened it ... nothing was saved", typed values stay in the boxes | `.error-summary` | built |
| Bad cursor | an error, drawn as one: `class="state state--error"` (2px error border, error-surface, first paragraph in error colour 6.42:1) with a "Start again" `a.button`. It is drawn as a neutral dashed box today | `.state--error` (exists, unused) | V-D7 |
| Success | `<p id="form-notice" class="notice" tabindex="-1">Your changes are saved.</p>`: white, 4px accent bar, focus ring accent | `.notice` | built |
| Busy | `aria-disabled=true` plus label swap ("Saving..."), grey, `cursor:progress` | `.button[aria-disabled]` | hover defect (R1) |
| 429 / wait | the sentence goes in the error summary with the duration in `<strong>`; typed values kept; no "Try again" control | `.error-summary` | wording built; `<strong>` V-D6 |
| Not found | `h1` "Record not found", one sentence, one `a.button` "Back to your businesses". Identical for another tenant's record, deliberately | plain page | built |
| Sign-in error | one summary sentence; **neither field is marked** (marking one would say which half was wrong); email kept, password cleared; focus to the summary | `.error-summary` | built; add "Forgotten your password?" |
| Signed out / session ended | redirect to sign-in with `next`; no message is drawn today. If ux names one it is a `.notice` above the `h1` | | gap |

### 6. Shippable checks

| Check | Result |
| --- | --- |
| Text contrast | ink 16.52 on surface; muted 7.69 / 7.04 on surface / base; accent 8.44 / 7.72; error 7.22 / 6.61 / 6.42 on surface / base / error-surface; every status pair in section 4 |
| Non-text 3:1 | input border 4.97 (4.42 on error-surface); nav bar 8.44; pill outlines (4.97 to 16.52); notice bar 8.44; focus ring 8.44 / 7.72 / 7.50 |
| Focus ring | 3px accent, 2px offset (`:focus-visible`); the notice and summary take programmatic focus with the same ring (error ring on the summary) |
| 320 px | rendered at 320 and 640: no horizontal scroll on home, record and the claim card (sign-in is the same card); the apps list is one column under 40 rem; the nav wraps |
| 200 % text | passes at 640 px, rendered. 320 px / 200 % passes on home, record and claim (rendered); no portal page has a rail |
| No JavaScript | the whole portal works: server-rendered, PRG, error summary above the `h1`. Script only moves focus and swaps the busy label. A hidden-by-script element: none |
| Forced colours | the pill keeps a 2px `ButtonText` border; `--wait` stays dashed (rule in R3); the nav bar is a border, so it survives |

### 7. Requests to frontend-architect

| Id | Request | Why no existing component serves | Smallest version | Risk to flows 3 and 4 |
| --- | --- | --- | --- | --- |
| R1 | Button cascade re-order (`portico.css`) | Sign out and every secondary action look primary; busy under pointer 2.15:1 | move 6 lines below `.button:hover` | visible on F3 decision buttons; before / after screenshot to the supervisor (ruling 14.6) |
| R3 | six `.status--*` modifiers (`portico.css`) | one pill for six meanings | 14 lines, CSS in `export.ui.md` | none: additive |
| R4 | `.meta` to `portico.css` | portal copy duplicates it | move | none |
| R6 | `_AccountHeader` links get `class="rail-link"`; business.css keeps them horizontal | two navigations | 1 partial, 4 lines | none |
| R7 | business.css: `main` cap 60 rem (`.shell:not(.shell--with-rail) > main`); `.card > .state` flat; `.apps li` two-column grid; `.record-form fieldset` margin 1.75 rem and `legend` 1.25 rem; `.businesses .actions {margin-bottom:0}` | the portal reads as an unfinished console page | ~12 lines, rendered at 1280 / 640 / 320 | none: business.css loads only on portal pages |

### 8. Deltas for the feature page owners

| Id | Delta | File |
| --- | --- | --- |
| V-D1 | "Not given" in `dd.meta` | `Staff/Business.cshtml` (and the portal facts, if shown) |
| V-D3 | `status--<kind>` from `app.Status`; hidden "Status: " | `_ApplicationList.cshtml` |
| V-D4 | hidden "Error: " before each field message | `Record.cshtml`, `Claim.cshtml` |
| V-D6 | wait duration in `<strong>`; no retry control | `Record.cshtml.cs`, `SignIn.cshtml.cs`, `Claim.cshtml.cs` (message text) |
| V-D7 | Bad-cursor block gets `state--error` | `Submissions.cshtml` |
| V-D8 | "Sent" and "Submitted" for the one date: pick "Submitted" (W8 #10, one word) | `_ApplicationList.cshtml` |
