# Surface spec: data export (`/staff/exports`)

Structural half (ux-designer), then the visual half (ui-designer), merged by design-lead, 27 Nov. Reconciled 27 Nov (`w9/specs-2r`).
Status: READY for dispatch. No code written. Visual delta ids carry a `V-` prefix; `R` ids are requests to frontend-architect.
No decision is open: supervisor decisions 8 to 11 settled the packaging (section 3.1).

> **Supersedes** the earlier export spec merged to main at `5ef0be6` (`w9/specs-1`), which is replaced by this file. This version is
> the base because it is read against the built page (BUILT and DELTA against `w3.2`) and carries the visual half; the earlier one was
> written before decisions 8 to 11 and before `w5.3`. Folded in from it: the exact failure-state words for a job that did not start;
> the wait said as "less than a minute", minutes or hours; the request-button hint about one export at a time and the one-hour window;
> the static contents card that stays visible with JavaScript off (E9); the "Keep it safe" personal-data note (E10); the column names
> from the single constant, as an optional disclosure (E2b); transition announcements; and its assertions (section 9, 9b).
> **Dropped from it:** the rail item for administrators only (the built rail offers Data export to every staff role where the page is
> served, and a viewer needs to watch progress); replacing the built `role="alert"` summaries with `role="group"` and a heading (the
> unification is deferred, W8 triage #10, and would add a round for no demo gain); the two readings of the download (settled as one ZIP);
> and its "D1 to D4" questions (answered by decisions 8 to 11).

Flow: **F5, a full export** (`tests/e2e/flows.ts` F5, STATUS.md flow 5). Job: let a city administrator ask for a complete
copy of the organisation's records, watch it get made, and take it away, and let every other staff member see where it stands.
Decision 6 (`docs/reviews/supervisor-decisions-2026-11-27.md`): the v1 export is **one full CSV export made of `businesses.csv`
and `submissions.csv`**. No other scope, no other format. Decisions 8 to 11 add: one ZIP, `row_count` is the total and the page says "N records", timestamps are UTC, the column list is one constant.

Baseline: UI on branch `w3.2` at `09c7491e`; API and database on `w5.2`
(`Features/Staff/StaffExportsEndpoints.cs`, `db/migrations/012_export.sql`). `Pages/` = `src/Portico.Api/Pages/`,
`Assets/` = `src/Portico.Api/Web/Assets/`. BUILT = on those branches, the conformance reference. DELTA = not built.
GAP = found here. OPEN = needs an answer from another window.

Today no worker exists, so a job never completes (W8 ux 1, owned by W5.2). This spec covers the page **once the worker is real**,
across the whole life of a job.

## 1. Information architecture

| | |
| --- | --- |
| URL | `/staff/exports` |
| Named entry point | Rail item **Data export** on every signed-in staff page (`Web/StaffUi.cs:117`). Both the item and the page exist only where `POST /api/staff/exports` is served: otherwise the item is absent and the page is a 404 (`Pages/Staff/Exports.cshtml.cs:22`), so nothing offers an export that would fail. BUILT |
| Current item | **Data export** has `aria-current="page"` (path prefix `/staff/exports`) BUILT |
| Who | Any staff role **sees** the list. Only an **administrator** sees the request button and the download links. The endpoints decide; the page only chooses what to offer (`Exports.cshtml.cs:17`) |
| Exit | Rail; **Sign out** (BUILT, shared script on this page, W3.2 item 6). Downloads leave as a file |
| Chrome | Staff shell: header, command bar with **Sign out**, rail, main |

## 2. Page layout, top to bottom

| # | Part | Words | Built |
| --- | --- | --- | --- |
| 1 | h1 | "Data export" | BUILT `Exports.cshtml:13` |
| 2 | Lede | "A full copy of this organisation's records, as spreadsheet files (CSV) in one ZIP download. It is yours to keep." (drop "requesting one is always available to administrators": three a day is the limit, so "always" is untrue) | BUILT with the untrue clause; **DELTA E1** |
| 3 | No-script message | `role=alert`: "The export page needs JavaScript, and it isn't running. Turn it on in your browser, then reload this page." | BUILT `:15-19` (W3.2 item 13). With script off the form and the list stay hidden and nothing is dead or "Loading" for ever. The **What you will get** card (row 6) is still shown: it is static text (E9) |
| 4 | Live region | `<p id="export-status" class="notice" role="status" aria-atomic="true">`, empty, present from first paint | BUILT `:20` |
| 5 | Alert slot | `#export-alert`: where a failure is told, focused (`tabindex=-1`) | BUILT `:21` |
| 6 | **What the file contains** | New card, section 3 | **DELTA E2** (W8 ux 8) |
| 7 | Request | Administrator: one button **Request export**. Everyone else: "Only an administrator can request or download an export. You can see here where each one stands." | BUILT `:23-42`, with two selects; the selects go, **DELTA E2** |
| 8 | **Exports** | `h2 "Exports"`, the latest five jobs, newest first, in a list | BUILT `:44-47` |

## 3. What the file contains, and how it is delivered (W8 ux 8)

**E2 (DELTA, answers W8 ux 8).** Delete the two single-option selects, **What to export** and **Format** (`Exports.cshtml:27-35`),
and the hint "Only a full export in CSV is available today, so these two have one choice each." A person is not asked a question with
one answer. In their place a `.card` headed **What you will get** states what the download holds, in a clerk's words. The card is
**server-rendered and always visible**, with JavaScript on or off (E9): it is static text, so nothing about it needs a script.
The contents come from the fixed column lists in code (decision 11, `ExportCsv.BusinessColumns`, `SubmissionColumns`,
`ManifestColumns` on `w5.3`; the worker may not widen them).

**What you will get**

> You download **one ZIP file**. Open it to find three spreadsheet files (CSV), which open in Excel, Numbers or any spreadsheet program.
> Dates and times in them are in UTC.
>
> **businesses.csv.** Every business on record: legal name, trading name, business type and category code (NAICS), contact name, email
> and phone, address, website, its status, where the record came from (online application, migrated or added by staff), whether the
> owner has claimed it, and when it was created and last changed.
>
> **submissions.csv.** Every application: the business it belongs to, the form and its version, its status, the email of whoever
> submitted it, when it was submitted and decided, and all the answers given, together in one column.
>
> **manifest.csv.** How many records each of the two files holds, and when the export was made.
>
> **Not included.** Staff notes and names, uploaded documents, sign-in details, security tokens and IP addresses.
>
> **Keep it safe.** The files hold names, email addresses and phone numbers. Store them securely and delete them when you no longer
> need them. Each export can be downloaded for one hour after it is ready, and only a few times, so save it where you keep your records.

Rules for these words: "NAICS" is shown only with "category code"; "answers" is the plain word for the JSON column; "uploaded
documents" is named in **Not included** because the owner's openapi once promised them (owner item 10), so a clerk is not surprised.
The page never prints the numbers 3 or 5 as limits: they are configuration (`ExportLimits`, `StaffExportsEndpoints.cs`). The hour is fixed
in the database function and is printed.

**E2b (optional disclosure, answers "the columns as listed").** Under the card, a native `<details><summary>Column names in each
file</summary>` holds two short lists of the exact column names in `<code>`, in file order. `details` is correct semantic HTML, works with
no script, and needs no new class. The lists are written from the constants above (acceptance 9b-14), never retyped: a column added by
the worker without the page fails a test. The names today: `businesses.csv` has `id, legal_name, dba, business_type, naics,
contact_name, contact_email, contact_phone, address_line1, address_line2, city, state, postal_code, website, status, source, claimed,
created_at_utc, updated_at_utc`; `submissions.csv` has `id, business_id, form_key, form_version, status, submitter_email,
submitted_at_utc, reviewed_at_utc, answers`; `manifest.csv` has `file, rows, made_at_utc, note`.

### 3.1 Packaging: settled, one ZIP

Decision 8: one ZIP (`application/zip`) holding `businesses.csv`, `submissions.csv` (and a `manifest.csv`, decision 9), each UTF-8 with a
BOM. The download is **one link**. Built on `w5.3` (`StaffExportsEndpoints.cs:229`, `portico-export-{jobId}.zip`, `ExportRunner.cs`). The
two-links reading, and every "per file" line in the earlier draft, are deleted. Consequences for the page:

| Item | Words and behaviour |
| --- | --- |
| Row title | "Full export (ZIP of two CSV files)" |
| Link in a complete row | One: **Download export (ZIP)**, `data-download`. Its name carries the request time (see E11) |
| Spoken at a click | "Preparing the download…", then "The download started. Check your Downloads folder." |
| Saved file name | The server's: `portico-export-{jobId}.zip`. The page does not rename it |
| Partial state | None: it is one file |
| Count in the row | **"{N} records"**, from `row_count` (decision 9: the total of both files). The page never says "rows" (a record is a business or an application). The per-file counts are in `manifest.csv`, inside the ZIP; the page does not show them |
| Test | `f6-data-export.spec.ts` unzips and checks both files and the BOM (decision 8: the e2e changes) |

Open caps are per job, one `opens` column, and the cap counts the one link: fine under one ZIP.

## 4. The life of a job: every state

Status values come from the API: `queued`, `running`, `complete`, `failed`. They never reach the screen as such. A row reads
**Full export** (title per 3.1), then its state, then "requested {date and time}" (`Assets/staff-exports.js:82-84`).

| # | State | Condition | Row says | Live region says (polite) | Built |
| --- | --- | --- | --- | --- | --- |
| 1 | **None yet** | `items` empty; administrator | `.state`: "No export has been requested yet. Use the form above to request one." Others: "No export has been requested yet." | | BUILT `staff-exports.js:76` |
| 2 | **Loading** | First load and Try again | `.state--loading` "Loading exports…", container `aria-busy="true"` | | BUILT `:109` |
| 3 | **List failed** | Network or non-200 on first load | Alert (focused) "We couldn't load the exports. Nothing was changed." with button **Try again**. A failed background refresh leaves the screen as it is | | BUILT `:114-119` |
| 4 | **Requesting** | Button pressed | Button `aria-disabled="true"`, not `disabled` (focus is kept). A second press does nothing | "Requesting the export…" | BUILT `:214-216` |
| 5 | **Already open** | 202 with `already_open` | The existing job is listed; no second one starts | "An export is already in progress, so no second one was started. It is listed below." | BUILT `:222`. The job may be another administrator's: the words do not say whose |
| 6 | **Queued** | `queued` | "Waiting to start" | on request: "Export requested. It is queued and will be listed here as Ready to download when it is done." | BUILT `:36,222`; polls every `Retry-After` (5 s) |
| 7 | **Running** | `running` | "Being prepared" | none on the change (a change every few seconds is noise) | BUILT |
| 8 | **Leave the page** | Any open job | A `.hint` under the h2 while a job is open: "You can leave this page. The export keeps going, and it is listed here when you come back." True: the list resumes on load (`:8-9,122`) | | **DELTA E5** |
| 9 | **Ready** (administrator) | `complete`, before `expires_at` | "Ready to download · requested {t} · {N} records · available until {t}" then the download link of 3.1 | "The export is ready to download." (only when watched to the end) | BUILT `:84-93`, `:156`; count words **E2** |
| 10 | **Ready** (viewer, reviewer) | `complete`, before `expires_at` | "Ready · requested {t} · {count} · available until {t}. An administrator can download it." No link | | **DELTA E3** (now it says "Ready to download" with no link and no reason) |
| 11 | **Downloading** | Click on a link | Link stays; a new tab or a modified click goes to the URL itself (works with no script) | "Preparing the download…" then "The download started." (the file is fetched, then saved from a blob) | BUILT `:176-207` |
| 12 | **Expired** | `complete`, past `expires_at`; or a click that gets 410 | Row: "Expired. Request a new one." (others: "Expired. An administrator can request a new one.") No link. A click that gets 410: alert "This export has expired. Request a new one." | | BUILT for the administrator `:87,167`; non-administrators **E3**; the row flips with no reload **E6** |
| 13 | **Downloaded, cap reached** | 429 `export_open_limit` (no `Retry-After`) | Alert "This export has been downloaded as many times as it allows. Request a new export." | | BUILT `:166`, word "opened" becomes "downloaded" (**E4**). The API never says how many are left, so the page never shows a count |
| 14 | **File cannot be read** | 503 `temporarily_unavailable` on download; the open is rolled back and not counted | Alert "The file could not be read just now. This attempt was not counted. Try again in a minute. If it keeps happening, request a new export." | | **DELTA E4** (today the generic "We couldn't download this export...") |
| 15 | **Failed** | `failed`, with `failure_code` | Row: "Failed: {reason}. Request a new export." Reasons in section 5 | "The export failed: {reason}. Request a new one." (when watched) | BUILT with wrong keys; **DELTA E7** |
| 16 | **Daily limit** | 429 `retry_later` on request | Alert (focused): "Your organisation has reached today's limit for new exports. Try again in about {wait}. Nothing new was started." | | BUILT `:228-230` as "Too many exports have been requested recently..."; **DELTA E8** |
| 17 | **Service busy** | 503 on request, with `Retry-After` | Alert: "The export service is busy. Nothing was started. Try again in about {wait}." | | **DELTA E8** (today the generic "We couldn't request the export...") |
| 18 | **Not allowed** | 403 | Alert: "This didn't go through: only an administrator can request an export, and the request must come from this site. Nothing was started." | | BUILT `:232` |
| 19 | **No network on request** | fetch fails | Alert: "We couldn't reach the server, so we can't tell whether the export was requested. Check the list below before you try again." | | BUILT `:233` |
| 20 | **Other failure on request** | any other status | Alert: "We couldn't request the export. Nothing was started. Try again in a moment." | | BUILT `:234` |
| 21 | **Session ended** | 401 anywhere | Redirect to `/staff/sign-in?next=%2Fstaff%2Fexports&reason=ended` | | BUILT `:68` |
| 22 | **Read-only role** | viewer, reviewer | No form; the sentence in section 2 row 7; the list, with E3 words; no download link; the polling continues (they may watch) | | BUILT `Exports.cshtml:41` |
| 23 | **Script off** | | Section 2 row 3. Everything is script-built, so with script off the page is the message and nothing else | | BUILT |
| 24 | **Over-length, duplicate** | | No text input. A double press is blocked (row 4) and the database returns the open job (row 5) | | BUILT |
| 25 | **Page not served** | `POST /api/staff/exports` not mapped | 404; no rail item | | BUILT |
| 26 | **Server fault on the page** | | G2 in `surface-flow2-journey.md` (no HTML error page for a page route) | | GAP |

Polling (BUILT `:127-161`): follows an open job every `Retry-After` seconds; stops for good on 403, 404, 410 and says "This export can
no longer be followed here. The list below shows where things stand."; waits while the tab is hidden; backs off on a network error.

### 4.1 The wait, said in words

`Retry-After` is in seconds and can be as long as 24 hours (`012_export.sql:254`). The page says **minutes under an hour and hours
above**, always rounded up, at least 1 (`staff-exports.js:99-105`): "less than a minute" (under 60 seconds), "about 1 minute", "about 12 minutes", "about 5 hours". W3.2
round 1 item 18 asked for minutes; "about 300 minutes" is not a thing a clerk can use, so the built rounding stands.

## 5. Failure reasons, in plain words (E7)

The built map has the wrong keys. It knows `object_missing`, `timeout`, `abandoned` (`Assets/staff-exports.js:37`); the database allows
exactly `storage_error`, `source_error`, `attempts_exhausted`, `internal`, `legacy`, `abandoned`
(`db/migrations/012_export.sql:131`). Five of six fall to "it did not finish". A failed export changes no records, and the reason
never contains a code.

| `failure_code` (never shown) | Row, after "Failed:" | When it happens |
| --- | --- | --- |
| `storage_error` | "the finished file could not be saved. Request a new export." | The worker could not store the file |
| `source_error` | "your records could not be read for the export. Request a new export. If it fails again, tell whoever supports this system." | The worker could not read the data |
| `attempts_exhausted` | "we tried several times and could not finish it. Request a new export. If it fails again, tell whoever supports this system." | Retries ran out |
| `internal` | "something went wrong on our side. Request a new export." | Anything else |
| `abandoned` | "it was not picked up in time. Request a new export." | Waited over 15 minutes to start, or a running job lost its worker (`012_export.sql:200,231-235`) |
| `legacy` | "it was made before the current export system and cannot be used. Request a new export." | A row from before migration 012; should only appear on old data |
| anything else, or missing | "it did not finish. Request a new export." | The BUILT fallback (`:39`) |

"Tell whoever supports this system" is deliberate: no support route exists in the product for a staff member (the tenant contact line is
for residents). **GAP X-G2**: the demo needs one named person.

## 6. Gaps and deltas, with what they answer

| ID | Kind | Finding | Answers |
| --- | --- | --- | --- |
| E1 | DELTA | Lede loses "always available". | Found here (untrue with a daily limit) |
| E2 | DELTA | Two selects out, contents card in, count labelled (section 3). The test `f5-full-export.spec.ts:16-17` selects by label **What to export** and **Format** and changes with it; so does the w5.2 spec. | **W8 ux 8** |
| E3 | DELTA | Non-administrators read "Ready. An administrator can download it." and, past the hour, "Expired. An administrator can request a new one." Today a viewer sees "Ready to download" with no link, for ever (`staff-exports.js:36,87`: the expiry text is `admin &&` only). | Found here |
| E4 | DELTA | Download refusal words: "downloaded" for "opened"; a 503 entry (`temporarily_unavailable`) added to `DOWNLOAD_REFUSAL` (`:165-171`). | Found here; W3.2 item 16 follow-through |
| E5 | DELTA | The "You can leave this page" hint while a job is open. | Found here |
| E6 | DELTA | When the page is open and `expires_at` passes, the row changes to Expired by itself (a timer set at render). Today `downloadable()` is evaluated only when the list renders (`:71`), so a left-open tab offers a dead link and meets the 410. Optional; cheap. | Found here |
| E7 | DELTA | Failure reasons from the real codes (section 5). | W8 ux 1 follow-through (worker real) |
| E8 | DELTA | 429 and 503 on request name the limit and the wait; 503 honours `Retry-After`. | W3.2 item 18 follow-through |
| E9 | DELTA | The **What you will get** card is server-rendered and visible with script off. With script off the page is otherwise the no-script message; a reader still learns what an export holds. | Folded from the earlier spec |
| E10 | DELTA | The personal-data note ("Keep it safe") inside the card, and the one-hour window said once in the card and once in the hint under the request button (below). | Folded; found here |
| E11 | DELTA | Several rows can each offer a download link. Each link's accessible name is "Download export (ZIP)" followed by a visually hidden " requested {date and time}", so two links are distinguishable (WCAG 2.4.4 and 2.5.3: the visible words come first). | Folded |
| E12 | DELTA | Request-area words: hint under **Request export**: "Only one export can run at a time, and the number you can request each day is limited. A finished export can be downloaded for one hour, so download it soon after it is ready." While an export is open the button is `aria-disabled` and described by "An export is already in progress. This page updates by itself.", and is released when the export is ready, failed or did not start. | Folded; found here |
| E13 | DELTA | The wait: under a minute reads "less than a minute"; a `Retry-After` of 2700 reads "about 45 minutes"; 18000 reads "about 5 hours" (section 4.1). The 429 never shows a number of seconds or a status code. | Folded; W3.2 item 18 |
| X-G1 | **GAP** | **Failed exports count against the daily limit.** `export_request` counts every `export_job` row in 24 hours, whatever its status (`012_export.sql:246-247`). A worker that fails three times in a demo locks the administrator out for up to 24 hours with nothing to show for it, and the 429 words cannot honestly hide it. Recommended: W5 excludes `failed` (or `failed` with `abandoned` and `internal`) from the count, or the page says "a failed export counts". Backend, so a request to W5, not a design change. | Found here |
| X-G2 | **GAP** | No support route for staff (section 5). | Found here |
| X-G3 | **GAP** | Wording owed to owner item 10: the page now says what is *not* in the file (uploaded documents), narrower than the openapi's old "Data Portability Commitment". Whether that meets the contract is the owner's check (decision 6). | Decision 6 |

## 7. Keyboard order, focus and what a screen reader hears

| Moment | Focus | Heard |
| --- | --- | --- |
| Arrival (new page load) | Top of page; skip link is first | Title "Data export - {Portal title}"; h1 |
| Tab order, administrator | Skip link, **Sign out**, rail (**Applications**, **Data export** current), **Request export**, then each download link in the list, newest first | The rail's `aria-current` reads as "current page" |
| Tab order, other roles | As above without **Request export** and without links | |
| **Request export** pressed | Stays on the button (`aria-disabled`, still focusable), then released | "Requesting the export…", then row 5 or row 6 text |
| Request refused (rows 16 to 20) | The alert (`#export-alert .error-summary`, `tabindex=-1`), moved by the script | The alert text (role `alert`) |
| Job completes while watching | Not moved | "The export is ready to download." |
| Job fails while watching | Not moved | "The export failed: {reason}. Request a new one." |
| Link pressed | Stays on the link | "Preparing the download…", then "The download started." or the alert of rows 12 to 14 (focused) |
| List failed | The alert; **Try again** is the next Tab stop | The alert text |
| Session ended | Sign-in page | Its own title; the staff sign-in page reads "Your session ended, so nothing more was saved. Sign in again to continue." |

Rules the page keeps: one polite live region for outcomes (`#export-status`), never `aria-live` on the list (it re-renders every poll); the
list is a real `<ul>`; every link has a name that says what it downloads (B has two, so the file name is in the name); no state is
carried by colour alone (each state has words); the Data export rail item is current by `aria-current`, not colour. Text size and 320 px
reflow are the visual half.

## 8. Components

Existing names: `.card`, `.card--narrow`, `.stack`, `dl.facts`, `.notice`, `.error-summary`, `.state`, `.state--loading`, `.hint`,
`.lede`, `.actions`, `.button`, `.meta` (`Assets/portico.css`, `Assets/staff.css`); shell rail and command bar (`Web/ShellModel.cs`).
`ul.exports` rows are script-built in `staff-exports.js`. **New, requested:** none beyond the contents card, which is a `.card` with
three short paragraphs.

## 9. Test checklist (flow 5, one journey through the page)

`tests/e2e/flows/f5-full-export.spec.ts` on w3.2 is the model. After this spec it must:
1. Reach the page by clicking the rail item **Data export**, not `goto` (today `:15` goes straight to `ROUTES.staffExports`, and `:44` does the same for the viewer).
2. Assert the **What you will get** card names `businesses.csv` and `submissions.csv`; assert there is no `select` and no label **Format**.
3. Click **Request export**; `role=status` says "queued" (BUILT `:18-19`).
4. Wait for the link (BUILT `:22-26`), download, check the BOM and reconcile rows to the database (BUILT `:28-37`); unzip it and assert `businesses.csv`, `submissions.csv` and `manifest.csv` are all there and that `manifest.csv` counts match the database.
5. A viewer and a reviewer: no **Request export** button (BUILT `:40-47`) and, with a complete export present, the E3 words and no link.
6. With script off: the message and no form (W3.2 item 13).
7. A failed job (fixture row with `failure_code = 'source_error'`): the row says "your records could not be read", not "it did not finish".
8. The 429 words with a wait in minutes or hours (fixture: three jobs in 24 hours).

### 9b. Assertions a test can make (folded and merged)

1. From `/staff/submissions`, the rail has a link **Data export**; following it lands on `/staff/exports` with `aria-current="page"`. No `goto`.
2. The page has no `<select>` and no label **Format** or **What to export**. (`f6-data-export.spec.ts` selects both by label today and changes with this page; the supervisor routes the test, W9 does not edit tests.)
3. The **What you will get** card contains `businesses.csv`, `submissions.csv`, `manifest.csv`, `Not included` and `Keep it safe`, with script on and off.
4. As `staff_viewer` and `staff_reviewer`: the page renders (not 404), no button named **Request export**, and no download link even for a complete export.
5. Double-activating **Request export** sends one `POST`; the button is `aria-disabled` and keeps `document.activeElement`.
6. A mocked 429 with `Retry-After: 2700` shows `about 45 minutes`; `59` shows `less than a minute`; `18000` shows `about 5 hours`; none shows `429` or `Retry-After`.
7. A job with each of the six failure codes shows its row in section 5; none shows the code.
8. A `complete` job past `expires_at` shows **Expired** and no link, for administrator and non-administrator alike.
9. A complete row reads "{N} records" with `N` equal to `row_count`, never "rows"; `Download export (ZIP)` is the link name, followed by a hidden request time.
10. A mocked 410, 429 `export_open_limit`, 404, 403 and 503 on download each focus the `#export-alert` summary with the section 4 words; none renders raw JSON.
11. A status change with no user action does not move focus.
12. With script off: the page contains the contents card, `needs JavaScript`, no "Loading exports" and no form. axe clean in both modes; 320 px, no horizontal scroll.
13. The downloaded ZIP holds the three files, each starting with the BOM, and `manifest.csv` counts equal the database counts.
14. The column names in the optional disclosure equal, as ordered lists, `ExportCsv.BusinessColumns`, `SubmissionColumns` and `ManifestColumns` (imported, not retyped).
15. No page text contains `scope`, `JSON`, `Retry-After` or a status code.

## 10. Not verified

- Nothing about the row count is open: `row_count` is the total of both files (decision 9; `ExportRunner` passes `businesses + submissions`).
- How long a real export takes; the page makes no promise about it (hence E5 says nothing about minutes).
- The exact `Retry-After` the API sends on a download 503 (`StaffExportsEndpoints.cs:217` passes 5).

---

# Visual half

Pairs with `export` (ux-designer). One surface: `/staff/exports` (console chrome, rail item "Data export"), built on w3.2 with
`staff-exports.js`. Scope is one full export, a ZIP of CSV files (supervisor decisions 6 and 8). Solid; no glass; no new token; no new runtime. The page is a small
tool for an administrator: a request, a wait, a file. Everything below was rendered at 1280, 640 and 320 CSS px from the w3.2 sheets plus the CSS in section 4.

### 1. Tokens, type, spacing

| Element | Value |
| --- | --- |
| Title / lede | `h1` 1.75 rem; `.lede` 1.0625 rem muted (7.69:1) |
| Page width | `#exports-page {max-width:48rem}` (R8). Today the form card and its selects run the full console width (1000 px selects at 1280) |
| Request card | `.card` 1 / 1.25 rem; a `dl.facts` (what the file contains, what opens it) then the button; no selects |
| Section heading | `h2` 1.25 rem "Exports" |
| Row | `.card` per export; head row `strong` (the title) and the status pill, gap 0.25 / 0.75 rem; meta 0.9375 rem muted; actions 0.75 rem above |
| Pill | 0.8125 rem / 600, see section 3 |
| List gap | 0.75 rem (grid), cards have margin 0 |

### 2. Hierarchy

One primary on the page: **Request export** (filled). **Download export (ZIP)** is an outlined secondary (`button button--secondary`) in the row it
belongs to, with the label in words. A download is the follow-up to a request, not a competitor to it; the pill beside it carries the
"ready" news. "Try again" inside an error summary is secondary as well (today `showAlert` builds it as a primary `.button`, so two filled
buttons are on screen after a load failure: V-D2). Non-admins see the explanatory `.state` instead of the form, and rows without a download.

### 3. Lifecycle status: what carries the meaning (WCAG 1.4.1)

The **word is always there and is what a screen reader reads**. A glyph and a border shape repeat it, so no state depends on hue.
Words are the ones `staff-exports.js` already uses; "Expired" is added as its own word.

| Lifecycle | Word | Class | Glyph (generated, empty alt) | Shape | Foreground / ground | Ratio |
| --- | --- | --- | --- | --- | --- | --- |
| queued | Waiting to start | `status--wait` | open circle | **dashed** 1px ink outline | ink on surface | 16.52:1 |
| running | Being prepared | `status--active` | filled circle | solid 1px ink outline | ink on surface | 16.52:1 |
| complete | Ready to download | `status--done` | check mark | solid **2px** accent outline | accent on surface | 8.44:1 (tenant #115c47 7.94:1) |
| expired | Expired | `status--ended` | en dash | solid 1px `border` outline, muted text | muted on surface; outline `border` on surface | text 7.69:1; outline 4.97:1 |
| failed | Failed | `status--failed` | multiplication sign | solid **2px** error outline on error-surface | error on error-surface | 6.42:1 (outline vs the white card 7.22:1) |

If the structural spec rewords a status (for example "Ready. An administrator can download it." for a non-administrator), the kind and class stay and only the word changes.

Five words, five glyphs, four border treatments (dashed, thin, 2px accent, 2px error) in one list: a person who cannot see hue can tell any
two rows apart by word alone, and by glyph without reading. "Expired" is derived (`complete` and `expires_at` in the past) for **every**
role; today it is derived only for administrators (`staff-exports.js:87`), so a reviewer sees "Ready to download" on a dead file (V-D2).
No animation on a running export: the pill is static, the page polls, a change is announced in the live region. Nothing to switch off for
reduced motion.

### 4. CSS (R3 for `portico.css`, R8 for `staff.css`). Rendered, except the last line of R8.

```css
/* R3, portico.css, after .status. Glyphs: plain content first (engines without the alt syntax), then content / "". */
.status::before { margin-inline-end: 0.3em; }
.status--wait { border-style: dashed; }
.status--wait::before   { content: "\25CB"; content: "\25CB" / ""; }
.status--active::before { content: "\25CF"; content: "\25CF" / ""; }
.status--action { background: var(--color-ink); color: var(--color-surface); }
.status--action::before { content: "!"; content: "!" / ""; }
.status--done { color: var(--color-accent); border: 2px solid var(--color-accent); padding-block: calc(0.05rem - 1px); padding-inline: calc(0.5rem - 1px); }
.status--done::before   { content: "\2713"; content: "\2713" / ""; }
.status--ended { color: var(--color-muted); border-color: var(--color-border); }
.status--ended::before  { content: "\2013"; content: "\2013" / ""; }
.status--failed { color: var(--color-error); background: var(--color-error-surface); border: 2px solid var(--color-error); padding-block: calc(0.05rem - 1px); padding-inline: calc(0.5rem - 1px); }
.status--failed::before { content: "\V-D7"; content: "\V-D7" / ""; }
@media (forced-colors: active) { .status--wait { border-style: dashed; } }   /* the existing 2px ButtonText rule would make it solid */

/* R8, staff.css */
#exports-page { max-width: 48rem; }
ul.exports { list-style: none; margin: 0; padding: 0; display: grid; gap: 0.75rem; }
ul.exports > li { margin: 0; }                       /* each li is also .card */
.exports-head { display: flex; flex-wrap: wrap; align-items: center; gap: 0.25rem 0.75rem; margin: 0 0 0.25rem; }
.exports-meta { margin: 0 0 0.25rem; color: var(--color-muted); font-size: 0.9375rem; }
.exports-meta span { display: inline-block; margin-inline-end: 1rem; }     /* no " · " text separators: they strand at a line start at 320 px */
ul.exports > li > :last-child { margin-bottom: 0; }                          /* not rendered */
```

Row markup the script should build (V-D2): `<li class="card"><p class="exports-head"><strong>Full export (ZIP of two CSV files)</strong> <span class="status status--done">Ready to download</span></p><p class="exports-meta"><span>Requested ...</span><span>4,203 records</span><span>Available until ...</span></p><p class="actions"><a class="button button--secondary" data-download href="...">Download export (ZIP)</a></p></li>`.

### 5. States

| State | Visual | Component | Verdict |
| --- | --- | --- | --- |
| Loading | solid-border box, muted text "Loading exports...", list `aria-busy` | `.state.state--loading` | built |
| Empty | dashed box naming what goes here and how: "No export has been requested yet. Use the form above to request one." (non-admin: the first sentence only) | `.state` | built |
| Populated | row cards, newest first, up to five | section 4 | **unstyled today** (browser bullets, one run-on line, "4203 rows" with no thousands separator, and "rows" where the count is records) **(rendered)** |
| In progress | the row shows `status--wait` or `--active`; the request button is `aria-disabled` only while the POST is in flight; the server answers `already_open` rather than starting a second | | built |
| Complete, ready | `status--done`, meta with row count and expiry, outlined **Download export (ZIP)** | | restyle |
| Expired | `status--ended`; no download control; meta says to request a new one | | V-D2 (derive for every role) |
| Failed | `status--failed`; meta gives the reason in words ("it took too long") and "Request a new one." | | restyle |
| Error, list fails to load | `.error-summary` in `#export-alert`, focus moves to it, sentence says what failed and "Nothing was changed", **secondary** "Try again" | `.error-summary` | V-D2 (button class) |
| Error, request fails / 403 / network | `.error-summary`, one sentence each. The network sentence says the request may or may not have gone through and to check the list first | `.error-summary` | built |
| Error, download refused (open cap, expired, 403, 404) | `.error-summary` with the words in `DOWNLOAD_REFUSAL`; never raw JSON | `.error-summary` | built |
| 429, request | `.error-summary`: "Too many exports have been requested recently; try again in about **5 minutes**. Nothing new was started." Duration in `<strong>`. **No retry control**: it cannot succeed until the wait ends. Follows `Retry-After` (seconds, minutes, hours) | `.error-summary` | wording built; `<strong>` V-D2 |
| 429, download (`retry_later`) | same, "Wait a moment" | | built |
| Not found (export gone, 404 on poll) | the page keeps working: the live region says it "can no longer be followed here" and the list reloads. A download 404 is an error summary | `#export-status`, `.error-summary` | built |
| Partial (background refresh failed) | nothing is drawn: the list stays as it was, by design | | built; acceptable |
| Success notice | `#export-status` `.notice`: "Export requested. It is queued ...", "The export is ready to download.", "The download started." White, 4px accent bar, ink text 16.52:1. **Collapsed when empty** (R2): today an empty bar shows at the top of the page **(rendered)** | `.notice` | R2 |
| Busy button | **Request export**: `aria-disabled=true`, muted on `base` 7.04:1, `border` outline 4.55:1, `cursor:not-allowed`; add `aria-busy`. Unreadable under the pointer today (2.15:1): R1 | `.button[aria-disabled]` | R1 |
| No JavaScript | `noscript` `.error-summary` says the page needs script; form and list stay `hidden`, so there is no dead form and no endless "Loading" | `.error-summary` | built |

### 6. Shippable checks

| Check | Result |
| --- | --- |
| Text contrast | every pill pair above; body ink 16.52; muted meta 7.69 on the white row; error text 7.22 on white; links 8.44 |
| Non-text 3:1 | pill outlines 4.97 to 16.52 (dashed ink 16.52); row border `border` 4.97 on surface; focus ring accent 8.44 on a row, 7.72 on `base`; the download button outline ink 16.52 |
| Focus ring | 3px accent, 2px offset on the download link, the request button, "Try again"; error summary 3px error ring (6.61:1 on `base`); the white ring in the header unchanged |
| 320 px reflow | rendered at 320 and 640: `scrollWidth` equals `clientWidth`; rows stack, pill wraps under the title; meta items wrap as blocks |
| 200 % text | 640 px passes (rendered). At 320 px with 200 % text the console **rail** overflows (378 of 320): `.rail ul {flex-wrap:wrap}` (R5, shared sheet, one declaration). The export content itself does not overflow |
| No JavaScript | page is honest without it (section 5). No layout or error display depends on script: the pill glyphs are CSS, the rows are built by script and so are absent without it |
| Colour not alone | section 3 |

### 7. Requests to frontend-architect

| Id | Request | Why no existing component serves | Smallest version | Risk to flows 3 and 4 |
| --- | --- | --- | --- | --- |
| R1 | **Taken: slice `w9/shell-3`.** Button cascade re-order in `portico.css` | busy "Request export" unreadable under pointer; `button--secondary` for Download and Try again is dead | cut and paste 6 lines | visible on F3 decision buttons; before / after screenshot to the supervisor (ruling 14.6) |
| R2 | `.notice:empty {margin:0;padding:0;border:0}` | stray bar at the top of the page | 1 rule | none |
| R3 | six status modifiers | the export list has no status component | 14 lines (section 4) | none: additive |
| R5 | `.rail ul {flex-wrap:wrap}` | rail overflow at 320 px / 200 % text | 1 declaration | negligible |
| R8 | the export list and the page width in `staff.css` | `ul.exports` has no rule | 8 lines (section 4) | none: a new class and one id; `staff.css` is not otherwise touched |

### 8. Deltas for the feature page owner (`staff-exports.js`, `Exports.cshtml`)

| Id | Delta |
| --- | --- |
| V-D2 | build the row as in section 4; give the pill its `status--*` class from the status (and `expired` derived for every role); `.toLocaleString()` the row count; "Try again" as `button button--secondary`; duration in `<strong>` on 429; `aria-busy` with `aria-disabled` on the request button |
| V-D9 | replace the two single-option selects with a `dl.facts` describing the file (W8 #8); copy is the structural spec's |
| V-D10 | `Request export` and the lede say "Businesses" and "full export" once; the list title says "Full export (ZIP of two CSV files)" once per row; the count reads "{N} records" |
