# Surface spec: Data export (`/staff/exports`)

W9, 27 Nov. Status: ready for dispatch once W5.2 lands the worker. Baseline read: `Pages/Staff/Exports.cshtml`,
`Exports.cshtml.cs` and `Web/Assets/staff-exports.js` on branch `w3.2` (922cc68). Contract read: `w5.1`
(`StaffExportsEndpoints.cs`, `db/migrations/012_export.sql`). Components named are those on `main` unless marked "arrives with w3.2".

This page already exists on `w3.2` and `w3.2` is mid-rework on `docs/reviews/W3.2-round1.md`. That list (items 6, 7, 13, 14, 16, 17,
18) stands and is not blocked by this spec. Where this spec asks for the same thing the item number is given; where it asks for
something the list does not, it is marked **NEW**. The builder finishes round 1 first.

## 1. Job

A staff administrator takes a complete copy of the organization's business records out of Portico, follows it while it is
prepared, downloads it, and knows what is in it. Flow 5 (export). The code and e2e call it F6; `DESIGN-DIRECTION` §2 lists it as F6.

The user is a staff administrator at the tenant (for the demo, someone at the City who is asked "can we get our data out?").
They are not an engineer. They want a file they can open in a spreadsheet, and they want to be told plainly what is and is not in it.

## 2. Decisions this spec needs from outside W9 (read these first)

| # | Question | Why it matters here | Spec default |
| --- | --- | --- | --- |
| D1 | **How the two files are packaged.** The v1 scope is decided (supervisor decision 6): one full export of `businesses.csv` and `submissions.csv`. `012_export.sql` fixes both. But the API on `w5.1` streams ONE `text/csv` named `portico-export-{id}.csv`, and the e2e `tests/e2e/flows/f6-data-export.spec.ts` (on `w5.2`) expects one CSV with a BOM whose first record contains `legal_name`. One CSV cannot hold two tables, so either the download is one `.zip`, or the page offers two links. | The page says what the file is. Words below are written for A and list what changes for B. | **A:** one `.zip` holding the two CSV files. |
| D2 | `row_count` on the job: businesses only, or both files? | The "N rows" line must be true. | Ask W5.2 to expose `businesses_count` and `submissions_count`. Fallback line below. |
| D3 | Time zone of the dates inside the CSV (`created_at`, `submitted_at`...). | A city clerk filters by date. | Page says "UTC". W5.2 confirms. |
| D4 | The exact submissions header: "form key and version" is one phrase in the SQL. Two columns (`form_key`, `form_version`) or one? | The page lists the column names. | The page reads the names from the worker's allow-list; no one retypes them (see acceptance 14). |

If D1 is B (two separate download links, `Download businesses.csv` and `Download submissions.csv`, per row), change: the lede (`two
spreadsheet files in one download` becomes `two spreadsheet files`), the first sentence of the contents section (no `.zip`), and the
link text. Each link then counts toward the open cap separately, which the page does not need to explain. Everything else holds.
(A third reading, one `businesses.csv` only, contradicts decision 6 and is not specified.)

## 3. Entry point and how the user gets here

- **Rail item "Data export"**, second after "Applications", in the shared rail (`ShellModel.Rail`, `nav.rail`, `aria-label="Staff"`).
  This is W3.2 round 1 item 7. Shown to **administrators only**: other roles have nothing to do here, and the rail should not offer
  a dead end. A non-administrator who follows a saved link or types the address gets the refused state (section 6, state R), not a 404.
  `aria-current="page"` on the item while on this page.
- The previous screen is any staff screen with the rail. There is no other entry point and none is needed.
- Sign-in `next=/staff/exports` returns here (already built).
- A staff member whose session ended is sent to `/staff/sign-in?next=%2Fstaff%2Fexports&reason=ended` (already built; keep).
- Page title: `Data export - {portal title}`. H1: `Data export`. One H1.

## 4. Information architecture, top to bottom

1. `h1` Data export
2. `p.lede`, one sentence plus an in-page link (words in section 8).
3. `p#export-status.notice[role=status][tabindex=-1]`, present and empty from first paint (a live region must exist before it changes).
4. `#export-alert` slot, directly above the request area. Holds at most one `.error-summary`.
5. **Request area** (administrators): `h2` Request an export; form with no fields; one primary button; one `.hint`.
   Non-administrators: state R in its place.
6. **Recent exports**: `section[aria-labelledby]`, `h2` Recent exports, `.hint` "The five most recent are listed.", the list.
7. **What is in the export** (`h2#contents`): reference, last. Linked from the lede so it is one Tab away from the top.

The primary action is first on the page and the reference comes last, so the commonest visit (request, wait, download) never scrolls.

## 5. Components

From `main` (`portico.css` and `_Layout.cshtml`): `ShellModel` rail and command bar, `h1`/`h2`, `.lede`, `.notice`, `.hint`, `.button`,
`.button--secondary`, `.button--quiet`, `.actions`, `.stack`, `.status` (pill, words not colour), `.state`, `.state--loading`,
`.state--error`, `.error-summary`, `.visually-hidden`.
Arrives with w3.2 merge (not on `main`): `.card`, `dl.facts`, the `data-once` double-submit handler in `portico.js`.

**Requests to `frontend-architect` (not licences to invent):**

- **R-E1 `record-list`**: a bordered list of rows, each with a title line, one or more meta lines, a `.status` pill and an actions
  slot. The exports list is its first user; `business.css`'s `.apps` and `.businesses` are the second and third. Until it exists the
  builder uses a plain `<ul>` with `.status`, `.hint` and `.actions` and adds no stylesheet.
- **R-E2 `status--attention`** (optional): an emphasised variant of `.status` for "Ready to download" and "Failed". Words stay;
  the variant must keep the contrast pairs in `portico-tokens.json`. Not required for approval.

No new component is needed for the contents section: it is headings, paragraphs and a bulleted list.

## 6. States

Legend: **JS** is the enhanced page. **no-JS** is the page with scripting off (section 9).

### Request area

| State | When | What the person sees |
| --- | --- | --- |
| **A. Ready to request** | Administrator, no export open | Button `Request export` (primary). Hint under it. |
| **B. Request going out** | After click, before the answer | Button gets `aria-disabled="true"`, text `Requesting…`; status says `Requesting the export…`. Never `disabled` (loses focus). A second click or Enter does nothing. |
| **C. Export open** | An export is waiting or being prepared (this request, an earlier one, or another admin's) | Button stays, `aria-disabled="true"`, `aria-describedby` points at the hint `An export is already in progress. This page updates by itself.` Re-enabled the moment the export reaches ready, failed or did not start. |
| **D. Already open on request** | 202 with `already_open: true` | Status: `An export is already in progress, so a second one was not started. It is listed below.` No error styling: nothing went wrong. |
| **E. Rate limited** | 429 `retry_later` with `Retry-After` seconds | Error summary (section 7). Title `The export was not requested`. Body: `Today's limit for new exports has been reached. You can request another in about {wait}. Nothing was started.` `{wait}` = whole minutes rounded up, written `45 minutes` / `1 minute`; from 120 minutes up, whole hours rounded up (`5 hours`); under a minute `less than a minute`. No `Retry-After`: `You can request another later.` The button is re-enabled; it is not hidden (the server decides, not the page). |
| **F. Refused (role)** | 403 on POST, such as a role changed mid-session | Error summary, title `The export was not requested`. Body: `Only an administrator can request an export. Nothing was started. If you are an administrator, reload this page and try again.` |
| **G. Could not reach the server** | network error on POST | Error summary, title `The export may not have been requested`. Body: `We could not reach the server, so we cannot tell whether the export was requested. Check the list below before you try again.` Then re-read the list. |
| **H. Server error** | any other status | Error summary, title `The export was not requested`. Body: `Something went wrong on our side. Nothing was started. Try again in a moment. If it keeps happening, contact {Tenant.Name} support.` followed by the contact line (`_ContactLine`, request R-F1 in `surface-business-followups.md`). |
| **R. Not an administrator** | Viewer or reviewer on the page | No form. `p.state`: `Only an administrator can request or download an export. You can see here where each one stands. To ask for one, contact an administrator at {Tenant.Name}.` The list below is shown read-only with no Download links. |
| **S. Session ended** | 401 from any call | Replace location with the sign-in page, `reason=ended` (already built). Nothing is shown first. |

### Recent exports (the list)

| State | What the person sees |
| --- | --- |
| **Loading** | `.state.state--loading` `Loading exports…`; container `aria-busy="true"`. JS only. |
| **Empty** | `.state`: administrator `No export has been requested yet. Select Request export above and it will be listed here with its progress.` Others `No export has been requested yet. An administrator can request one.` |
| **Populated** | One row per export, newest first, at most five. Row anatomy below. |
| **Error** | `.state.state--error`, `h3` `The list of exports did not load`, `p` `Nothing was changed. Try again.`, `.button--secondary` `Try again`. Takes focus on first load; a failed quiet refresh leaves what is on screen (existing behaviour, keep). |
| **Partial: progress cannot be checked** | After three failed progress checks in a row, the status says once `We cannot reach the server to check progress. We will keep trying.` and polling continues with back-off (existing). Cleared by the next success. |

**Row anatomy.** Each row is one `li`. In reading order:

1. Title: `Export requested {when}` where `{when}` is `Nov 27, 2026, 2:05 PM UTC` in a `<time datetime>`.
2. `.status` pill with the state words below.
3. One meta line (`.hint`) from the table below.
4. Actions: `Download export (.zip)` link when downloadable. The link text is followed by
   `<span class="visually-hidden"> requested {when}</span>` so several links stay distinguishable (WCAG 2.5.3 holds: the visible words are first).

| API state | Pill | Meta line |
| --- | --- | --- |
| `queued` | `Waiting to start` | `It will start shortly. You can leave this page; the export carries on without you.` |
| `running` | `Being prepared` | `It is being put together now. You can leave this page; it will be here when you come back.` |
| `complete`, not expired, administrator | `Ready to download` | `Ready. {counts}. Available until {expires_at}, one hour after it was made.` Link shown. |
| `complete`, not expired, other role | `Ready to download` | `Ready. {counts}. Only an administrator can download it.` No link. |
| `complete`, past `expires_at` | `Expired` | `This export expired at {expires_at}. A finished export can be downloaded for one hour. Request a new one.` No link. |
| `failed`, code `abandoned` | `Did not start` | `It did not start, so it was cancelled. Nothing was lost. Request a new export.` |
| `failed`, `storage_error` | `Failed` | `The file could not be saved. Request a new export.` |
| `failed`, `source_error` | `Failed` | `We could not read the records. Request a new export.` |
| `failed`, `attempts_exhausted` | `Failed` | `We tried several times and could not finish it. Request a new export. If it keeps failing, contact {Tenant.Name} support.` |
| `failed`, `legacy` | `Expired` | `This export was made before a system update and can no longer be used. Request a new export.` |
| `failed`, `internal` or anything else | `Failed` | `Something went wrong on our side. Request a new export.` |

`{counts}`: if D2 gives two counts, `{n} businesses and {m} applications`; fallback `{n} rows`.
A failed export still counts toward the daily limit (the database counts every job in 24 hours). The page does not promise otherwise.

The baseline `FAILURES` map in `staff-exports.js` keys on `object_missing`, `timeout`, `abandoned`. Only the last exists. The database
allows `storage_error`, `source_error`, `attempts_exhausted`, `internal`, `legacy`, `abandoned` (`012_export.sql`, failure_code check).
**NEW:** key the words on those six.

### Download

| State | What the person sees |
| --- | --- |
| Starting | Status `Preparing the download…`; link keeps focus. |
| Started | Status `The download started. Check your Downloads folder.` |
| Opened too often | 429 `export_open_limit`. Error summary, title `The download did not start`. Body: `This export has been opened as many times as it allows. Request a new export.` |
| Expired | 410 `export_expired`. Title `The download did not start`. Body: `This export has expired. Request a new one.` |
| Not found | 404. Body: `We could not find that export. It may have been removed. Reload this page to see the list as it is now.` |
| Not allowed | 403. Body: `Only an administrator can download an export. Nothing was downloaded.` |
| Temporarily unavailable | 503. Body: `This export cannot be read right now. Try again in a moment.` |
| Offline | Body: `We could not reach the server, so the download did not start. Check your connection, then try again.` |

All are `.error-summary` (section 7), none shows the API's JSON. With scripting off the same words must still arrive (W3.2 round 1
item 16: a page, not raw JSON). Never show a status code or an error code.

## 7. The error-summary pattern on this page

One pattern for every refusal above, the same one `Register/Form.cshtml` uses (W2.1 rounds 1 to 3), so a reader meets one shape:

```html
<div id="export-alert-summary" class="error-summary" role="group" tabindex="-1" aria-labelledby="export-alert-title">
  <h2 id="export-alert-title">{title}</h2>
  <p>{body}</p>
  [<p class="actions"><button class="button button--secondary">Try again</button></p>]
</div>
```

`role="group"`, not `role="alert"`: focus moves to it, and an alert on top would announce twice (the reasoning is in `Form.cshtml`). The
baseline uses `role="alert"` with no heading; replace it. The summary replaces any earlier one in `#export-alert`. It is removed when
the next request starts. No field links: there are no fields.

## 8. Exact words

**Lede.** `Download a full copy of the records {Tenant.Name} holds about registered businesses and their applications, to keep or to move to another system. The export is two spreadsheet files in one download. <a href="#contents">What is in the export</a>`

**Request area.** `h2` `Request an export`. Button `Request export`. Hint: `Only one export can run at a time, and the number you can request each day is limited. A finished export can be downloaded for one hour, so download it soon after it is ready.`

**Success status** (live region, after 202): `Export requested. It is waiting to start. This page updates by itself.`

**Transition announcements** (one each, never on a poll that changed nothing):
`The export is being prepared.` / `The export is ready to download. It is available for one hour.` /
`The export failed. {meta line reason}. Request a new export.` / `The export did not start and was cancelled. Request a new export.`

**Progress cannot be followed** (poll gets 403, 404 or 410): `We can no longer show this export's progress. The list shows where things stand now.`

**Contents section** (`h2#contents` `What is in the export`):

> `The download is one .zip file. Open it to find two spreadsheet files (CSV). They open in Excel, Numbers and Google Sheets. Dates and times are in UTC.`
>
> `h3` `businesses.csv`
> `One row for each business registered with {Tenant.Name}.`
> `Columns: id, legal_name, dba, business_type, naics, contact_name, contact_email, contact_phone, address_line1, address_line2, city, state, postal_code, website, status, source, claimed (true or false), created_at, updated_at.`
>
> `h3` `submissions.csv`
> `One row for each application a business has submitted.`
> `Columns: id, business_id, {form columns per D4}, status, submitter_email, submitted_at, reviewed_at, answers.`
> `The answers column holds everything the applicant typed into the form, as one block of text in JSON format.`
>
> `h3` `Not included`
> `Internal staff notes. Who an application was assigned to or reviewed by. Uploaded documents. Passwords, sign-in links and other security details. The activity log. IP addresses.`
>
> `h3` `Keep it safe`
> `The files contain names, email addresses and phone numbers. Store them securely and delete them when you no longer need them.`

Column names are shown exactly as they appear in the file header, in monospace `<code>`. A paragraph wraps them (the `p` rule
`overflow-wrap: anywhere` applies), so 320 px does not scroll sideways.

The two single-option selects on the baseline (`What export`: Businesses; `Format`: CSV) and the hint `Only full export in CSV
available today, so one choice each` are **removed** (NEW; W8 ux 8). A control with one option is a dead control. If scope or format
ever has a second value the control returns with it.

**Rail item** `Data export`. **Page title** `Data export - {portal title}`.

## 9. Without JavaScript

The page's script does the list, the request, the polling and the download refusals. The role gate, the rate limit and every refusal
are the server's, so scripting off changes how much is shown, never what is allowed.

- **Required floor** (W3.2 round 1 item 13, already specified there): a plain statement and no dead controls. The request form and the
  list stay `hidden`; no "Loading…" that never ends. `<noscript>` `.error-summary` as today, in the section 7 shape:
  title `This page needs JavaScript`, body `The export page needs JavaScript, and it is not running. Turn it on in your browser, then reload this page.`
  Nothing about the file contents depends on script: the **contents section is server-rendered and visible** (NEW; it is static text).
- **Target, if W4 has capacity, not required for approval:** the server renders the list at first paint (no Loading state, no flash), and
  the form posts to this page (`POST /staff/exports`, antiforgery, empty body, 303 back to `GET /staff/exports` with the outcome in the
  `.notice`). A no-script reader then uses `Request export`, then reloads (a `Check again` link `href="/staff/exports"`, `.button--quiet`, shown while an export is
  open) until `Ready to download`, then the Download link, which is a plain GET and already works. Times show in UTC with the
  `UTC` label. All state words are those in section 6.

## 10. Keyboard order, focus, announcements

Tab order: skip link, rail (`Applications`, `Data export`), then main: the `What is in the export` link, `Request export`, any
`Try again`, the Download link(s) in list order. Nothing else is focusable. No custom shortcuts. Enter and Space activate the button.

| Moment | Focus | A screen reader hears |
| --- | --- | --- |
| Page load | Nothing moves | Title `Data export - {portal title}`, then main |
| First list load fails | The `state--error` block (`tabindex="-1"`) | `The list of exports did not load`, then its text |
| Click `Request export` | Stays on the button | `Requesting the export…` (polite) |
| Request accepted | Stays on the button | `Export requested. It is waiting to start. This page updates by itself.` |
| Request refused | The error summary (focus moves, `.focus()`) | The summary's title, then the body |
| Status changes on its own (queued to running, to ready) | **Does not move** (never steal focus from an automatic change) | The matching transition announcement, once |
| `Try again` on the list | Moves to the list `h2` (`tabindex="-1"`) after it loads | `Recent exports` |
| Click Download link | Stays on the link | `Preparing the download…`, then `The download started. Check your Downloads folder.` |
| Download refused | The error summary | Title, then body |

The status paragraph is `role="status"`, `aria-atomic="true"`, outside any `aria-busy` region, and present from first paint. One pending
announcement at a time: a new one cancels the older (existing `say()` behaviour, keep). The list section is `aria-busy="true"`
only while it loads. Polling stops while the tab is hidden and on 403, 404 and 410 (W3.2 round 1 item 17).

Focus visibility, touch size and contrast come from the shared stylesheet (the tested tokens); nothing here adds a colour.

## 11. Differences from the baseline on `w3.2`

| Baseline | Spec | Overlaps round 1? |
| --- | --- | --- |
| Rail has no Export item | Rail item `Data export`, admins only | item 7 |
| Two single-option selects | Removed; contents described instead | NEW (W8 ux 8) |
| File not described | Contents section, always visible | NEW (W8 ux 8) |
| No mention of the one-hour window | Stated in the hint, each ready row and the transition announcement | NEW |
| No personal-data note | `Keep it safe` | NEW |
| Failure words keyed on `object_missing`, `timeout` | Keyed on the six real failure codes | NEW |
| 429 says `about N seconds`/`minutes`, `Nothing new was started` | `in about {wait}`, minutes then hours | item 18 |
| `role="alert"` summary, no heading | Section 7 pattern | NEW |
| `same site` wording in the 403 text | Dropped (jargon) | NEW |
| Download refusal raw JSON with JS off | Page with the same words | item 16 |
| `hidden` form and a noscript message | Floor as baseline; contents visible; target is server render | item 13 |
| Poll stops on 403/404/410, pauses hidden | Keep | item 17 |
| `Sign out` dead | Shared script | item 6 |

## 12. Acceptance checks a test can assert

1. As `staff_admin`, from `/staff/submissions`, the rail contains a link named `Data export`; following it lands on `/staff/exports` with `aria-current="page"` on it. No `goto`.
2. As `staff_viewer` and `staff_reviewer`, the rail has no `Data export` item; `GET /staff/exports` renders (not 404) with no button named `Request export`, and with the text `Only an administrator can request or download an export`.
3. The page has no `<select>`. (Replaces the `selectOption` calls in `f6-data-export.spec.ts` lines for scope and format: **that e2e must change in step with this page**; the supervisor routes it, W9 does not edit tests.)
4. `getByRole('button', { name: 'Request export' })` exists for an administrator and is the only `.button` that is not `--secondary`/`--quiet` on the page while a ready export is not downloadable; while an export is Ready, the Download link is the primary action and `Request export` stays a button.
5. Click `Request export` twice quickly: one `POST`, one row. The button has `aria-disabled="true"` (not `disabled`) and keeps focus. Status text matches `/waiting to start/`.
6. With an open export, `Request export` has `aria-disabled="true"` and its accessible description contains `already in progress`.
7. A mocked `429` with `Retry-After: 2700` shows `in about 45 minutes`; `Retry-After: 59` shows `less than a minute`; `Retry-After: 18000` shows `5 hours`; no `Retry-After` shows `later`. In all three the text contains `Nothing was started` and contains no digit string `429`.
8. Each failure code in the table renders its listed meta line; none shows the code text (`storage_error` and the others are absent from the DOM).
9. A `complete` row whose `expires_at` is past shows pill `Expired`, no link, and the text `A finished export can be downloaded for one hour`.
10. A `complete` row in date shows the link `Download export (.zip)` with a visually hidden suffix; the accessible name starts with `Download export`.
11. A mocked 410, 429 `export_open_limit`, 404, 403 and 503 on download each focus an element with `role="group"` whose heading text is `The download did not start`, and none renders `{"error"`.
12. Status changes without a user action do not change `document.activeElement` (assert unchanged across a poll cycle).
13. With JavaScript disabled: the page contains the contents section text (`businesses.csv`, `submissions.csv`, `Not included`, `Keep it safe`), the text `needs JavaScript`, no element with text `Loading exports`, and no visible form. axe has no violations in either mode.
14. The column names in the contents section equal, as ordered lists, the worker's allow-list constant for each file (one source of truth, imported not retyped). A column added to the worker without the page fails this test.
15. 320 px: no horizontal scroll with five rows and the contents section (WCAG 1.4.10).
16. The page `<title>` is `Data export - {portal title}`; exactly one `h1`; no page-level text contains `Retry-After`, `429`, `403`, `JSON` or `scope`.
