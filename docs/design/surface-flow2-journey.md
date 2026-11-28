# Surface spec: flow 2, claim and update (the journey spine)

Structural half (ux-designer), then the visual half (ui-designer), merged by design-lead, 27 Nov.
Status: READY for dispatch. No code written. Visual delta ids carry a `V-` prefix; `R` ids are requests to frontend-architect.

Flow: **F2, a migrated business claims its record and updates it** (`tests/e2e/flows.ts` F2; STATUS.md flow 2).
Its job: take a person from a staff member's open application to an owner who has saved a change and can see their
applications, with no step that needs an address typed, and no step that stops.

Baseline: branch `w3.2` at `09c7491e` (the `src/` tree is identical to `e725734`). Paths below are relative:
`Pages/` = `src/Portico.Api/Pages/`, `Web/` = `src/Portico.Api/Web/`, `Assets/` = `src/Portico.Api/Web/Assets/`.

- **BUILT** = on w3.2; this spec states it as the conformance reference.
- **DELTA** = not built; says what changes and which open item it answers.
- **GAP** = found here, owned by no list.

The four surfaces of the journey have their own specs: `surface-claim-invite.md` (staff business page and
`/account/claim`), `surface-business-portal.md` (sign-in, account, record, applications). This file owns only the
joins between them.

## 1. The journey, as one path

Two people, five places. Staff act in steps 1 to 5 and 13. The owner acts in 6 to 12.

| # | Who | Screen | URL | Named entry point (exact text on the previous screen) | Exit (exact text) | Built |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Staff | Staff sign-in, two steps (password, then code) | `/staff/sign-in` | Front door: the one address a person is given. Any `/staff/*` page sends a signed-out visitor here with `?next=` | Button **Sign in**, then **Verify**; lands on `next` | BUILT `Pages/Staff/SignIn.cshtml.cs`, `Assets/staff.js:235-290` |
| 2 | Staff | Applications (split view, list left) | `/staff/submissions` | Rail item **Applications** (`Web/StaffUi.cs:117`); or landing from step 1 | The row link, which is the business's name, inside the table named **Applications** | BUILT |
| 3 | Staff | Application detail (right pane) | `/staff/submissions/{id}` | The row link from step 2 (pushState, so the URL is the deep link, `Pages/Staff/Submissions.cshtml.cs:25`) | Link **Business record**, beside **Business** in the facts list | BUILT `Assets/staff.js:901` |
| 4 | Staff | Business page | `/staff/businesses/{id}` | **Business record** from step 3 | Button **Send claim invitation** (stays on the page). Back: see section 2 | BUILT `Pages/Staff/Business.cshtml` |
| 5 | Staff | Same page, invitation made | `/staff/businesses/{id}` | Button **Send claim invitation** | Nothing on screen. The link leaves the product (step 6) | BUILT `Assets/staff-business.js:56-69` |
| 6 | Staff or whoever looks after the outbox, then the owner | The invitation message (an outbox file today; an email when a real mailer exists) | `{tenant host}/account/claim?token=...` | The link in the message. This is the one address a person is *given*, so a test may `goto` it | The link | BUILT (mailer: `Infrastructure/Mail`); real mail is PILOT-READINESS gap 12 |
| 7 | Owner | Claim your business | `/account/claim?token=` | The link in step 6 | Depends on the state: **Create account and claim** (new), **Sign in** then **Add this business to my account** (existing account), nothing (dead link) | BUILT `Pages/Account/Claim.cshtml` |
| 8 | Owner | Sign-in, only for an owner who already has an account | `/account/sign-in?next=/account/claim?token=...` | Link **Sign in** on step 7 (`Claim.cshtml:77`) | Button **Sign in**; returns to the claim page (`SafeNext` allows it) | BUILT |
| 9 | Owner | Your account | `/account` | Redirect after the claim (`Claim.cshtml.cs:73`), or **Sign in** | Link **Edit details** on the business | BUILT; success notice is DELTA D4 |
| 10 | Owner | Record, edit | `/account/records/{id}` | **Edit details** from step 9 | Button **Save changes** | BUILT |
| 11 | Owner | Record, saved | `/account/records/{id}?saved=1` | Button **Save changes** (post, then 303) | Nav link **Your applications** | BUILT `Record.cshtml:25` |
| 12 | Applicant (the same person) | Your applications | `/account/submissions` | Nav link **Your applications** (`Pages/Account/_AccountHeader.cshtml:8`); home also shows the latest five and **See all your applications** | Button **Sign out** | BUILT; words DELTA D3, D6 |
| 13 | Staff | Business page again | `/staff/businesses/{id}` | Same path as steps 2 to 4 | Reads **Claimed by its owner** and "This business has already claimed its record." | BUILT `Pages/Staff/Business.cshtml:27`, `.cs:72` |

Rule for the test: steps 2 to 5, 7 to 12 are reached by clicking the named entry point. The only addresses a test may
type are step 1 (front door) and step 6 (the link the owner is given).

## 2. The three questions

### 2.1 Can staff get from `/staff/submissions/{id}` to the business page and back without the address bar?

**There: yes**, but only from an application (BUILT, `Assets/staff.js:901`).

**Back: only by the browser's Back button.** The business page is a full page load, so Back returns to
`/staff/submissions/{id}` with the application reselected. That works and is the reference. Inside the page there is
nothing: the only link out is **Back to applications**, and only in the not-found state (`Pages/Staff/Business.cshtml:20`).
The rail's **Applications** works but lands on `/staff/submissions` with no application selected and the filters reset.
The rail also marks nothing current on this page, because `_Layout.cshtml:92` marks `aria-current` by path prefix and no
rail item starts `/staff/businesses`. A keyboard or screen-reader user does not know where they are.

| ID | Kind | Change | Answers |
| --- | --- | --- | --- |
| D1 | DELTA | The staff detail's link becomes `/staff/businesses/{business_id}?from={submission id}` (`Assets/staff.js:901`). The business page, when `from` is a valid id, shows a first line in main: link **Back to application** to `/staff/submissions/{from}`. With no `from`, or an invalid one, it shows **Back to applications** to `/staff/submissions`. The link is plain `<a>`, first in `<main>`, before the h1. `from` is only a link target: the staff page decides what exists. | W3.2 round-1 item 7, finished: it added the link in, not the way back. No W8 item |
| D2 | DELTA | The rail marks the right item on the business page. Preferred: **G1** below (a **Businesses** rail item whose prefix `/staff/businesses` matches). Fallback: `RailItem` takes an optional list of extra path prefixes (`Web/ShellModel.cs:17`), so **Applications** is current on `/staff/businesses/*`. A request to frontend-architect: `ShellModel` is shared. | W3.2 round-1 item 7 |
| G1 | **GAP** | **A migrated business with no application cannot be reached by any link.** The only door to `/staff/businesses/{id}` is an application's detail (section 2.1; `Assets/staff.js:901` guards on `d.business_id`). F2 is titled "a *migrated* business claims its record", and a migrated record (`source = 'migration'`, `db/migrations/001_schema.sql:65`) has no application. The e2e passes only because its fixture business has an accepted application (`f2-claim-and-update.spec.ts:36-37`). `GET /api/staff/businesses` already exists (viewer, paged, 100 cap, audited), with no page. Smallest fix, no new backend: a rail item **Businesses** and a page `/staff/businesses` listing name, contact email, **Claimed** or **Not yet claimed**, each name linking to the business page. Paged with **Show more businesses**; no search (search is deferred to NOTES). Four states: loading, empty ("No businesses are on record yet."), error, populated. The supervisor decides; without it, the demo must pick a record that has an application. | F2 title; found here |

### 2.2 Can the owner get from the outbox link to editing the record with no dead end?

**The happy path has none.** Link, claim page, password twice, **Create account and claim**, account home, **Edit details**,
record. Five clicks, no typed address.

Dead ends found on the unhappy paths:

| Where | What the owner sees | Why it is a dead end | Fix |
| --- | --- | --- | --- |
| Claim page, signed in, account not allowed to claim | "This account cannot claim a business yet. Confirm your email address first." (`Features/Auth/BusinessAuthEndpoints.cs:337`) | There is no "confirm your email" screen or endpoint, and the page has no nav and no contact line | DELTA D5 in `surface-claim-invite.md` |
| Claim page, signed in, any failure | "Your account was not created. Nothing was changed. Try again." (`Claim.cshtml.cs:94`) | Wrong sentence: no account was being created | DELTA D5 |
| Claim page, signed in | No account nav, no **Sign out**. A person signed in as the wrong account cannot switch (`Claim.cshtml` has no `_AccountHeader`) | | DELTA D5 |
| 413 page on any portal POST | "remove or shrink the largest files" (`Web/RequestTooLargeGuard.cs:63`) | The portal takes no files | DELTA in `surface-business-portal.md` |
| Any page, a server fault | The API's JSON error body, no page (`Program.cs:113-117` handles every route as an API call) | See G2 | G2 |

| ID | Kind | Finding |
| --- | --- | --- |
| G2 | **GAP** | There is no HTML error page for a page route. `app.UseExceptionHandler` answers every unhandled exception and every pool-exhausted 503 with the API's JSON (`Program.cs:113-117`). A resident or a clerk who hits one sees raw JSON, the same defect W3.2 item 16 fixed for the export download. Design-direction §8 requires an error state per surface. Spec: a page-route error state in the shell, h1 "Something went wrong on our side", "Nothing was changed. Try again in a moment.", a link to the page's parent. Shell-wide, so it belongs to the shell owner. |

### 2.3 What does an applicant whose application is "more information needed" see? Is it a dead end?

**Yes, today it is a dead end.** In `/account` and `/account/submissions` the row shows the form's word for the status
(`Pages/Account/_ApplicationList.cshtml:13`; the seeded forms say **More information needed**,
`db/seed/001_lakeforest.sql:50,87`) and nothing else. Staff notes are internal and never shown to the applicant
(`W3-contract.md`, endpoint 3: "no notes and no staff names"), so the applicant is not told what is missing, who to ask,
or how. There is no way to answer inside the product.

The dependency W8 ux 3 names is already met. The tenant contact setting exists: `TenantView.SupportEmail` and
`SupportPhone` (`Web/TenantView.cs:19-53`), seeded for Lake Forest (`db/seed/001_lakeforest.sql:8`), already used on the
claim page's dead-link state (`Pages/Account/Claim.cshtml:20-25`). The footer that carries them is not drawn on signed-in
portal pages, because they set `ViewData["Shell"]` and `_Layout.cshtml:108` draws the footer only when there is no shell.
So the contact is on the sign-in and claim pages and on **no** page the applicant sees while signed in.

| ID | Kind | Change |
| --- | --- | --- |
| D3 | DELTA | Under a row whose stored status is "needs more information" **or** "declined", `_ApplicationList.cshtml` adds one line from the tenant contact setting. Needs more information: "{Tenant name} needs something more from you. Contact them to find out what: {email link}, {phone link}." Declined: "Decided on {date}. If you have questions about the decision, contact {Tenant name}: {email link}, {phone link}." With neither email nor phone set: "Contact {Tenant name} to find out more." (the name only; flagged in G3). The stored status picks the line; the form's word is still the status shown. Answers W8 ux 3. |
| G3 | **GAP** | A declined applicant has the same dead end as needs-more-information (no reason, no route) and W8 ux 3 names only the second. A tenant with no support email or phone gets a contact line with no route in it. The seed has both; the tenant setup should require one. |

## 3. Journey-level states

Each surface spec owns its states. These are the ones that cross a join.

| Join | Situation | What each side shows |
| --- | --- | --- |
| 5 to 6 | Mailer is the outbox | Staff: "The invitation link for {email} is ready in the outbox. It has not been emailed: whoever looks after the outbox passes it on." (BUILT, `Assets/staff-business.js:64`). The product does not show the link; it is a credential. |
| 5 to 6 | Staff presses the button twice within 10 minutes | Second press is blocked (`aria-disabled`); a reload and press gives the 429 words, "The link already sent still works." (BUILT `:74`) |
| 6 to 7 | A newer invitation replaced this link | Owner sees the dead-link page. Words say "replaced" (DELTA D5) |
| 7 to 9 | Claim succeeds | Lands on `/account`. DELTA D4: a notice "{Business name} is now on your account." with focus on it |
| 9 to 12 | The business has no applications (a migrated record) | "You have not submitted any applications yet. ..." (words DELTA D6). True, and not an error |
| 11 to 12 | Applicant has `needs_info` | D3 |
| 12 to 4 | Staff reload after the claim | "Claimed by its owner" and the invitation card says "This business has already claimed its record." BUILT |

| ID | Kind | Change |
| --- | --- | --- |
| D4 | DELTA | After a successful claim the 303 goes to `/account?claimed=1`. The page shows `<p id="form-notice" class="notice" tabindex="-1">{Business name} is now on your account.</p>` above the account nav; the shared script already focuses `#form-notice` (`Assets/portico.js:8`), so it is announced. No notice on a plain visit or a reload of `?claimed=1` after sign-out (the page reads the flag only when signed in). |
| D6 | DELTA | W8 ux 10: the word for the date is **Submitted** everywhere (portal list `_ApplicationList.cshtml:8` says "Sent"; empty states say "sent"). Detail in `surface-business-portal.md`. |

## 4. Keyboard and screen reader, per arrival

| Step | Focus on arrival | What is announced | Tab order inside the new view |
| --- | --- | --- | --- |
| 3 | The application heading in the pane (`#detail-title`, `tabindex=-1`) | The heading; the list-status live region | Facts links (**Business record**), then the pane's sections |
| 4 | Top of the page (new load). Skip link is first | Page title "{Legal name} - {Portal title}" | Skip link, **Sign out**, rail (Applications, [Businesses], Data export), main: **Back to application** (D1), **Send claim invitation** |
| 5 | Stays on **Send claim invitation** (`aria-disabled`, still focusable) | Live region `#invite-status` (present from first paint): "Making the invitation…", then the result sentence | Unchanged |
| 5, failure | The error summary (`#invite-alert`, `tabindex=-1`) | The alert text | Summary, then the button |
| 7 | Top of the page. Skip link first | Title "Claim your business" (or the dead-link title) | Skip link, then main: password, confirm, button |
| 7, error | `#error-summary` (`Assets/portico.js:8`) | The summary; title starts "Error: " | Summary links go to the field and focus it (`:40-47`) |
| 9 | `#form-notice` after D4, else the top of the page | "{Business name} is now on your account." | Account nav, then **Edit details** |
| 10 | Top of the page | Title "Details for {Legal name}" (DELTA D7 in `surface-business-portal.md`) | Account nav, then the fields in order, **Save changes**, **Cancel** |
| 11 | `#form-notice` (BUILT `Record.cshtml:25`, `Assets/portico.js:8`) | "Your changes are saved." | Account nav first, so the form is reached by Tab or the skip link |
| 12 | Top of the page | Title "Your applications" | Account nav, then the list in order |

## 5. Test checklist: one journey through links, not `goto`

Reference: `tests/e2e/flows/f2-claim-and-update.spec.ts` on w3.2. "Now" = what the test does at that line. A reviewer ticks
each row and rejects a `goto` that is not step 1 or step 6.

| Step | Assertion the walk must make | Now | Needed |
| --- | --- | --- | --- |
| 1 | Sign in through the UI; URL is the queue | `:33-35` through `signInStaffUI` | none |
| 2 | Click the row link inside `getByRole('table', {name:'Applications'})` | `:36-37` | none |
| 3 | After the click the URL is `/staff/submissions/{id}` and `#detail-title` is the business name | not asserted | add |
| 4 | Click **Business record**; URL ends `/staff/businesses/{id}` (with `?from=` after D1); h1 is the legal name | `:38-39` (URL only) | add the h1 |
| 4b | Click **Back to application** (D1); URL is `/staff/submissions/{id}` and the application is selected. Then click **Business record** again | missing | add |
| 4c | The rail shows one `aria-current="page"` on the business page (D2 or G1) | missing | add |
| 5 | Click **Send claim invitation**; `role=status` contains "ready in the outbox" and not "emailed" | `:40-42` | none |
| 6 | Read the link from the outbox; `goto` it. This is the second allowed `goto` | `:45-50` | none |
| 7 | The page names the business once; password mismatch shows the error summary focused, title starts "Error: " | summary only in `business-portal.spec.ts:148-161`; not in this journey | add to the journey |
| 7 | Fill both passwords, click **Create account and claim** | `:53-56` | none |
| 9 | URL is `/account`; the business is listed; `#form-notice` is focused and says "{name} is now on your account." (D4) | `:58-59` (name only) | add the notice |
| 10 | Click **Edit details**; URL is `/account/records/{id}`; fill the phone | `:65-67` | none |
| 11 | Click **Save changes**; `#form-notice` says "Your changes are saved." and is focused | `:68-70` | none |
| 11 | DB: phone, `account_id`, tokens consumed, `business.updated` audit by the new account | `:72-82` | none |
| 12 | Click nav link **Your applications**; the application for this business is listed with its status word (the form's word, "Registered" or "Certified" after W2.5) and "Submitted on {date}" | missing (the list is checked only for the seeded owner, `:96-105`) | add |
| 12b | Fresh sign-in as the claimed account through the UI, then the same list | `:62-64` (sign-in only) | add the list |
| 13 | As staff, reload the business page: "Claimed by its owner" and "This business has already claimed its record." | missing | add |
| needs_info | A fixture application in "needs more information": its row carries the contact line with a `mailto:` link (D3) | missing | add |
| end | Click **Sign out**; URL is `/account/sign-in` | in `business-portal.spec.ts:106` only | add |

One fragile line: step 2 selects the filter by label **Accepted** (`:36`). That is the generic word, and the queue shows the
form's own word ("Registered", "Certified"), so the test must keep selecting by the generic label with **All forms** chosen,
or it breaks when W2.5 relabels the seed.

## 6. Components and exact words used across the journey

Shared, by existing name: `.card`, `.card--narrow`, `dl.facts`, `.notice`, `.error-summary`, `.state`, `.hint`, `.lede`,
`.actions`, `.button`, `.button--secondary`, `.field`, `.field--error`, `.field-error`, `.stack`, `nav.rail`, `.rail-link`
(`Assets/portico.css`); `_AccountHeader` (portal nav); `StaffUi.SignedInShell` (staff rail). **New, requested:** a back-link
line for the staff business page (reuse the application detail's `back-to-list` pattern, `Assets/staff.js:880-887`);
a `RailItem` extra-prefix option (D2); a contact-line partial for `_ApplicationList` (D3).

Link and button names a test depends on (change them only together with the test): **Business record**, **Send claim
invitation**, **Create account and claim**, **Add this business to my account**, **Sign in**, **Edit details**,
**Save changes**, **Your applications**, **Sign out**.

## 7. Not verified

- What `claim_business` returns when a signed-in account's email differs from the invitation's mailbox (the page may show
  the dead-link page or the not-eligible error). Read in `db/migrations/008` before D5 words are fixed.
- Whether the demo runs staff and owner in one browser (shared cookie jar is separated by host and cookie name, so fine) or on
  two machines.

---

# Visual half

Pairs with `flow2-journey` (ux-designer). Surfaces already built on w3.2; this specifies how the journey looks as one thing and what
is wrong with it. Component names are as in `inventory-observed.md` (this directory). All screens are solid: no glass (there is no text-free chrome
region here besides the command bar, which stays as built).

### 1. The journey, and the one primary action on each screen

| Step | Screen | Chrome | Primary (filled `.button`) | Secondary, receding |
| --- | --- | --- | --- | --- |
| 1 | Staff application detail, new "Business record" link | console, rail | (the page's own decision buttons) | the link is a plain `a` under the heading, `.meta` size; never a button |
| 2 | Staff `/staff/businesses/{id}` | console, rail | **Send claim invitation** | none on the page |
| 3 | (email in the outbox: outside the product) | | | |
| 4a | `/account/claim`, new account | public header, `.wrap` | **Create account and claim** | none |
| 4b | `/account/claim`, account exists | public | **Sign in** (an `a.button`) | none |
| 4c | `/account/claim`, signed in | **console chrome** (signed in, so the email shows in the bar), no portal nav | **Add this business to my account** | none. The same page therefore has two chromes, by sign-in state: acceptable, both navy with the gold rule |
| 5 | `/account/sign-in` | public | **Sign in** | "Forgotten your password?" as a plain link below the card (W8 #9) |
| 6 | `/account` | console, no rail, portal nav | **none, by design**: a hub. Its actions are the "Edit details" and "See all" links | Sign out (secondary, outlined) |
| 7 | `/account/records/{id}` | console, portal nav | **Save changes** | Cancel (plain link); Sign out (secondary) |
| 8 | `/account/submissions` | console, portal nav | none | "Show more applications" (secondary) |

Rule held on every screen: at most one filled button in the content area. Sign out is always the outlined secondary. This only works
once the button cascade is fixed (R1 below): today `.button--secondary` is overridden and Sign out is a filled cobalt button on steps 6 to 8.

### 2. Continuity across the journey

| Thing | Treatment | Why |
| --- | --- | --- |
| Header | navy, gold 4px rule, tenant name (`.org` 0.9375 rem) above the title (`.site-title` 1.25 rem / 600). Public pages show the portal title; signed-in portal pages show "Your business account" and the email in `.account-name` | already built; keeps both products one brand (gold is the non-text accent, 2.66:1 on white so never text there) |
| Page title block | `h1` 1.75 rem / 1.25, then `.lede` (muted, 1.0625 rem) | one pattern on every screen of the flow |
| Cards | `.card` (1 / 1.25 rem padding, 1px `border`, 0.375 rem radius). Narrow forms use `.card--narrow` (28 rem) | W3.2 already promoted it |
| Measure | public pages 44 rem (`.wrap`). Signed-in portal pages: **cap `main` at 60 rem** (R7); today they run edge to edge | a 150-character lede at 1440 px reads unfinished **(rendered)** |
| Status vocabulary | one pill component for both the owner and the reviewer (R3), kinds in section 4 | the applicant list, the Business page and the export list stop disagreeing |
| Signed-in identity | email in the command bar only. The page `lede` repeats it on `/account` | keep; it is the only "who am I" cue |

### 3. States by step

Every row is a visual that exists today unless marked NEW. "Where" is the component. Colour never carries a state alone: each has words, and each of the two non-neutral ones has a second cue (bar, glyph, weight).

| State | Steps | Visual | Where | Verdict |
| --- | --- | --- | --- | --- |
| Loading | all portal and Business pages | none needed: server-rendered, the browser's own page load. Staff exports list and queue show `.state--loading` ("Loading ..." solid border, muted text 7.69:1) | `.state--loading` | built |
| Empty | 6, 8 | `.state` dashed box. **Inside a `.card` it draws a box in a box**: make `.card > .state` flat (border 0, padding 0) | `.state` | fix in business.css (R7) |
| Error summary | 4a, 5, 7 | `.error-summary`: 3px `error` border, `error-surface` fill, `error` links, ink body text; first in `main`; focus ring 3px `error` | `.error-summary` | built; first sentence must say what failed and that nothing was saved (the copy already does) |
| Field error | 4a, 5, 7 | 2px `error` border + `error-surface` fill + bold `error` message under the field; `aria-invalid`. Message text is the non-colour cue | `.field--error`, `.field-error` | built; add the hidden "Error: " prefix on Claim and Record (V-D4) |
| Partial | 6 | list capped, then "See all your applications" plain link; 8: "Show more applications" secondary button | `.apps`, link / `.button--secondary` | built |
| Success notice | 7 (saved); NEW on 6 after claiming | `.notice`: white, 4px `accent` left bar, ink text 16.52:1, tabindex -1, focus ring `accent` | `.notice` | built on Record. After a claim, `/account` should show the same notice (V-D5) |
| Busy button | 4a-c, 5, 7 | `aria-disabled=true`: label swapped ("Saving..."), muted text on `base` (7.04:1), `border` outline (4.55:1), `cursor:not-allowed` (and `progress` with `aria-busy`) | `.button[aria-disabled]` | **defective on hover**: 2.15:1, see R1 |
| 429 / wait | 2, 4a-c, 5, 7 | **A sentence in the existing error summary with the duration in `<strong>`; no "Try again" button** (a retry cannot succeed until the wait ends). Dedicated claim-link page when the GET itself is limited: `h1` + paragraph, same words | `.error-summary`; plain page | built except the `<strong>` and no-retry rule (V-D6) |
| Not found | 1, 2, 7 | `h1` + one sentence + **one** `a.button` back ("Back to applications" / "Back to your businesses"). Staff 404 and portal 404 look identical to other tenants' records on purpose | plain page | built |
| Stale (412) | 7 | error summary, first sentence "Your record changed since you opened it ... nothing was saved", typed values kept | `.error-summary` | built |
| Link expired or used | 4 | `h1`, paragraph, then the contact route **in a `.card.card--narrow` with `dl.facts` (Email, Phone)**; "sign in" stays an inline link; no button | NEW arrangement of existing parts | V-D6 |

### 4. Status vocabulary (WCAG 1.4.1: the word, a glyph and a shape each carry it; colour is only a bonus)

Add six modifiers to `.status` (R3). The word is always in the DOM text and is what a screen reader reads; the glyph is generated
content with an empty alternative (`content: "x" / ""`, plain `content` first for engines without the alt syntax), so it is not read twice.

| Kind | Applicant word (stored key) | Export word | Business page | Glyph | Shape | Foreground / ground | Contrast |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `--wait` | Submitted (`submitted`) | Waiting to start | | open circle | **dashed** 1px ink outline | ink on surface | 16.52:1 |
| `--active` | In review (`in_review`) | Being prepared | | filled circle | solid 1px ink outline | ink on surface | 16.52:1 |
| `--action` | Needs more information (`needs_info`) | | | `!` | **filled** ink pill | surface on ink | 16.52:1 |
| `--done` | Certified (`accepted`) | Ready to download | Claimed by its owner | check mark | solid **2px** accent outline | accent on surface | 8.44:1 (tenant #115c47: 7.94:1) |
| `--ended` | Declined (`declined`) | Expired | | en dash | solid 1px `border` outline | muted on surface | text 7.69:1, outline 4.97:1 |
| `--failed` | | Failed | | multiplication sign | solid **2px** error outline, error-surface fill | error on error-surface | 6.42:1 |

Why this is enough: within any one list every word is different and every glyph is different, and the two states a person must act
on or notice (waiting, needs information) also differ in shape (dashed, filled). In forced-colors mode the existing 2px `ButtonText`
border applies; a one-line rule keeps `--wait` dashed. Not-yet-claimed on the Business page is `--wait` ("Not yet claimed").
The applicant list gets a hidden "Status: " before the word. The queue keeps its plain `.status` (flow 3 unchanged).

### 5. Shippable checks

| Check | Result |
| --- | --- |
| Text contrast (all pairs above, plus body ink 16.52 on surface, 15.12 on base; muted 7.69 / 7.04; error 7.22 on surface, 6.61 on base) | pass, every pair 4.5:1 or better |
| Non-text 3:1 (input border 4.97 on surface, 4.42 on error-surface; focus ring accent 8.44 / 7.72 / 7.50 on surface / base / error-surface; white ring on ink 16.52; notice bar 8.44; status outlines above) | pass |
| Focus ring | `:focus-visible` 3px solid accent, 2px offset; error summary ring `error` 6.61:1 on base; header ring white. No new focusable element is added |
| 320 px reflow | rendered at 320 and 640 CSS px: `scrollWidth` equals `clientWidth` on home, claim, record, exports, Business. The apps list collapses to a single column under 40 rem |
| 200 % text | passes at 640 px (what 200 % browser zoom gives a 1280 window). At 320 px with 200 % text the console rail overflows (378 of 320): `.rail ul {flex-wrap:wrap}`, R5. Low: staff screens |
| JavaScript off | every portal screen is server-rendered; error summary precedes the heading so it is seen without script focus. Staff Business invite and exports need script and say so in a `noscript` message (see claim-invite and export) |
| Tenant colour | `--color-accent` may be the tenant's, only when BrandPalette passes it (4.5:1 on surface and base, white on it 4.5:1). Every accent use above is text or an outline on surface or base, so it holds. **Gap, not mine to fix:** BrandPalette does not check `gold` on a tenant `ink`: the lightest ink it accepts (#6e6e6e) gives the header rule and skip-link ring 1.92:1 against a 3:1 need. The demo tenant keeps #0b1f3a (6.21:1) |

### 6. Requests to frontend-architect

| Id | Request | Why no existing component serves | Smallest version | Risk to flows 3 and 4 |
| --- | --- | --- | --- | --- |
| R1 | Re-order the button block in `portico.css`: `.button`, `.button:hover`, then `--secondary` (+hover), `--quiet` (+hover), then `[disabled]`/`[aria-disabled]`, then `[aria-busy]`. Optional R1b: `.button {text-decoration:none}` (an `a.button` is underlined today) | the variants exist and are overridden; a busy button is unreadable under the pointer | cut and paste, no new rule | **Visible**: F3's non-accept decision buttons, "Try again", "Clear filter", "Cancel" become outlined. That is the intended design and every pair stays 16.52:1, but it changes a screen that passes today: needs a before and after screenshot to the supervisor (ruling 14.6). Axe unaffected |
| R2 | `.notice:empty {margin:0; padding:0; border:0}` in `portico.css` | empty live-region stubs draw a stray bar | one rule. Not `display:none`: the region stays in the accessibility tree | none |
| R3 | `.status--wait/--active/--action/--done/--ended/--failed` + the forced-colors dashed rule in `portico.css` (CSS in the export doc's section 4) | one status pill, six kinds | 14 lines | none: no existing element carries a modifier |
| R4 | Move `.meta` to `portico.css`; delete the `.apps .meta` colour | needed outside the console | move | none |
| R5 | `.rail ul {flex-wrap:wrap}` | overflow at 200 % text on a phone | one declaration | negligible: wraps instead of overflowing below 56 rem |
| R6 | `_AccountHeader`: give the two links `class="rail-link"`; business.css keeps the nav horizontal at every width (`.account-nav .rail-link {display:inline-block; border-left:0; border-bottom:3px solid transparent}`, current: bottom bar accent) and drops its own `[aria-current]` rule | two navigations that look unrelated | partial plus 4 lines, rendered and checked | none: the partial is portal-only |
| R7 | business.css: `.shell:not(.shell--with-rail) > main {width:100%; max-width:60rem; margin-inline:auto}`; `.card > .state` flat; `.apps li` two-column grid (ref, form, dates left; status pill top right) under 40 rem single column; `.record-form fieldset {margin:1.75rem 0 1.25rem}` and `legend {font-size:1.25rem}` | portal looks like an unfinished console page | 10 lines, rendered at 1280, 640 and 320 | none: business.css is portal-only (the staff sign-in `main` has no rail either, but business.css is not loaded there) |

### 7. Deltas for the feature page owners (markup and script, not stylesheet)

| Id | Delta | Page |
| --- | --- | --- |
| V-D1 | Business page: show claimed state as `<span class="status status--done">Claimed by its owner</span>` / `--wait` "Not yet claimed" beside the `h1`; "Not given" in `dd.meta`; the invite `noscript` becomes the same `.error-summary` the exports and queue pages use | `Staff/Business.cshtml` |
| V-D11 | Invite card: move `#invite-status` and `#invite-alert` under the `.actions` row so the pressed button does not move; minutes in `<strong>`; see `claim-invite.ui.md` | `Staff/Business.cshtml`, `staff-business.js` |
| V-D3 | `_ApplicationList`: add `status--<kind>` from `app.Status`, and `<span class="visually-hidden">Status: </span>` | `Account/_ApplicationList.cshtml` |
| V-D4 | Claim and Record field errors: prefix `<span class="visually-hidden">Error: </span>` as `_Field` does | `Claim.cshtml`, `Record.cshtml` |
| V-D5 | After a claim, `/account` renders `<p id="form-notice" class="notice" tabindex="-1">` | `Index.cshtml` |
| V-D6 | 429 sentences: duration in `<strong>`, no retry control; expired-link contact route as `.card.card--narrow` with `dl.facts` | `Claim.cshtml` |
