# 8 Dec demo walkthrough, six flows

W9, 27 Nov. A script for whoever drives the demo, written from the code and the e2e specs, **not from a recorded run**: nothing here was
clicked through. Every line marked **[main]** is on `main` today; every line marked **[after integration: branch]** exists only once that
branch is merged and served (`w2.4-scanner` for flows 1 and 6, `w3.2` for flow 2 and the export page, `w5.3` for the export worker). Read
`git show <branch>:<path>` to check a word. Section 3 lists where the built screen contradicts a spec, ranked by how visible it is in the room.

Synthetic data only (supervisor decision 4). Nothing below uses a real person or business.

## 0. Before anyone sits down

| What | How | Why it bites |
| --- | --- | --- |
| The app, served | `bin/serve-app.sh <checkout> <port>` against a throwaway database; HTTPS with a self-signed certificate; open `https://lakeforest.localhost:<port>` (the tenant comes from the host name; `othercity.localhost` is the second tenant). Accept the certificate warning once, before the room fills | A different host name is another tenant or "not found" |
| **The scanner process**, a second process | The same binary with `--role scanner`. It runs the virus scan **and the export worker** (`w5.3`, `ScannerHost.cs`) | Without it an uploaded file stays "Awaiting virus scan" and an export stays "Waiting to start" for ever, and nothing on screen says the process is missing |
| Accounts | `tests/E2eProvision` writes them, with known passwords and a fresh TOTP secret per run: `admin@e2e.lakeforest.test` (Ada Admin, `staff_admin`), `reviewer@e2e.lakeforest.test` (Rae Reviewer), `viewer@e2e.lakeforest.test` (Vera Viewer), password `E2e-staff-passw0rd-1!`; owner `owner@e2e.lakeforest.test`, password `E2e-business-passw0rd-1!` | There is no presentable demo seed: the names the audience will read are `E2E Owned Coffee LLC`, `E2E Unclaimed Consulting` (section 3, item 3) |
| The authenticator | Put each staff user's `totpSecret` (in the accounts JSON the provisioner wrote) into an authenticator app on a phone. Staff sign-in is two steps and cannot be skipped | A code works once; if it is refused, wait for the next 30-second code, do not retype the same one |
| The outbox | The directory the app was started with (`Mail__OutboxPath`, `$WORK/outbox` under `serve-app.sh`). Each claim invitation is one JSON file with the link on its own line. The mailer **writes a file; it does not send email** | Flow 2 needs a person to read that file and open the link. Say so out loud (section F2) |
| The tenant's contact details | Lake Forest: `economicdevelopment@lakeforestca.gov`, `(949) 461-3567` | They appear in footers and dead-link pages |
| Rehearsal limits | **Do not request more than two exports on the database you will demo on.** The database allows 3 new exports per tenant per 24 hours, **failed ones included** (`012_export.sql`), and the page then says "try again in about N hours" | A third rehearsal export locks the administrator out of flow 5 on the day. Re-provision the database instead |
| A fresh submission | `E2eProvision` creates one `submitted` application per run (`E2E Owned Coffee LLC`). A decided one is not re-offered | Re-run the provisioner (it also resets lockouts) before the demo, not during |

### Demo data (a presentable seed instead of the e2e names)

`tests/E2eProvision` has a second profile, `demo`, which provisions a fictional city in place of the e2e rows. The e2e profile is the default and is unchanged (`bin/demo-seed-proof.sh` runs the baseline and the current build side by side and requires identical rows). Same guard as the e2e profile: it refuses unless the server is on this machine and the database carries the `portico:e2e-throwaway` marker (so `bin/serve-app.sh`'s database, or `setup.sh` with `DB=portico_e2e`).

```
PORTICO_E2E_DB="Host=127.0.0.1;Port=<port>;Database=<the database serve-app.sh printed>;Username=<superuser>;Password=<its password>" \
  dotnet run --project tests/E2eProvision -- --profile demo --keys <serve work dir>/keys --port <app port>
```

Passwords and TOTP secrets are generated when you run it and **printed once to stdout**: copy them into the authenticator and your notes then, nothing else holds them (no file, nothing committed). Open `https://larkmoor.localhost:<port>`.

**Running it again resets the demo** (the demo city only; no other tenant's row is touched, and a test proves it). It adds no rows, issues new passwords and secrets, and puts back what a rehearsal changed: the claim tokens and the account a claim created (so `hello@juniper-thread.example.com` can be claimed again), the seven applications as seeded (same ids and references, decisions and notes re-written, so the three `submitted` ones are open again), the businesses' details, and every "hours ago" restarted from now. It does **not** undo what it cannot know: applications you submitted through the public form (flows 1 and 4), exports you requested (the three-a-day limit), and the files in the outbox directory. After a rehearsal that used those, provision a fresh database instead.

| Account | Role | Sign in |
| --- | --- | --- |
| Larkmoor Administrator | `staff_admin` | `admin@larkmoor.example.org` |
| Larkmoor Reviewer | `staff_reviewer` | `reviewer@larkmoor.example.org` |
| Larkmoor Viewer | `staff_viewer` | `viewer@larkmoor.example.org` |
| Pennywhistle Lane Café LLC (owner) | business account | `owner@pennywhistle-cafe.example.com` |

The city is a copy of Lake Forest's configuration and its two forms, renamed "City of Larkmoor". Eight invented businesses and seven applications, all on `example.com` / `example.org` and 555-01xx numbers:

| Flow | What the data gives it |
| --- | --- |
| F3 | `Pennywhistle Lane Café LLC`, a `submitted` application at the top of the queue (the owner's account holds the business); two more `submitted` (`Larkmoor Cycle Cooperative`, and a home-occupancy one, `Hollowbrook Candle Works`) so a rehearsal does not use up the demo. Also one each `in_review` (`Quillfeather Print Shop`), `needs_info` (`Tidewater Tutoring Collective`, with a note) and `declined` (`Copperline Heating Services`), each with its history |
| F2 | `Juniper & Thread Studio`: source "migration", **no account**, contact email `hello@juniper-thread.example.com`, and an **accepted** application (Registered). Nobody holds that mailbox, so the claim page creates the account. `Foxglove Flower Stall` is a second unclaimed migrated record with an email and no application |
| F1, F4, F6 | The two active forms, in the city's own name ("The City of Larkmoor does not issue business licenses.") |
| F5 | Eight businesses and seven applications for the export to count |

The command prints the record ids and references. Section 3 item 3 is closed by this, once the demo is provisioned on the database you present from; the e2e provisioner is still what the Playwright suites use.

**Suggested running order** (it tells one story; the flows are numbered as the charter numbers them): **F1** a resident registers with a file ->
**F3** staff review that application and decide it -> **F2** staff invite the owner, the owner claims and edits -> **F4** the second form type -> **F5** a full export -> **F6**
the form again under a screen reader. F6 goes last because it is the one that needs the room to be quiet.

---

## F1. A resident registers, with an attachment

**Who and where.** An anonymous visitor on a phone-sized or desktop browser. **Status:** the form **[main]**; the file control, "Uploading…", the confirmation words **[after integration: `w2.4-scanner`]**. The size pre-check (gap 27, W2.10) is **not built**: **do not choose a file over 10 MB, and never more than 5 files**, or the visitor can meet "connection reset" instead of a page.

| # | Where | Do | The screen must show | One next action |
| --- | --- | --- | --- | --- |
| 1 | `https://lakeforest.localhost:<port>/register/commercial_registration`, signed out | Open it | Tab title "Business Registration Form"; header "City of Lake Forest" and the portal title; one `h1` **Business Registration Form**; the lede "Registration is voluntary and free. The City of Lake Forest does not issue business licenses."; **"All fields are required unless marked optional."** before the first field | Fill "Legal business name" |
| 2 | same | Press **Submit** with nothing filled (shows the error handling; skip if short on time) | Tab title **"Error: Business Registration Form"**; first thing in the page: a boxed **"There is a problem"** list, one link per missing field; each field is also marked in red with its message | Activate the first link: focus jumps to that field |
| 3 | same | Fill the required fields: legal name, type of business (select), street address, City and State (pre-filled "Lake Forest", "CA"), ZIP, contact name, **Email** | Each field has a visible label, not just a placeholder | Go to "Supporting documents" |
| 4 | same, "Supporting documents" **[after integration: w2.4-scanner]** | "Attach any supporting documents": choose one small PDF | A hint "PDF, JPEG, PNG or Word (.docx) files. Up to 5 files, 10 MB each."; after choosing: the file's name and size in a list and "1 file chosen." | **Submit** |
| 5 | same | Press **Submit** | The button reads "Uploading…" and "Uploading 1 file. Keep this page open." (a moment) | Wait for the next page |
| 6 | the same URL, new page | (nothing) | Tab title "Submission received"; `h1` **Submission received**; "Your reference number is **{REF}**"; "Keep this number…"; **[after integration]** "City of Lake Forest will review your submission. This page is your confirmation: we do not send one by email, so keep the number above." and the contact line | Say the reference aloud, and keep it: flow 3 opens this application |

**Screen reader, key moments.** Page load reads the title, then `h1`, then "All fields are required unless marked optional." Each control reads its label, its hint and "required". After the empty submit: the **title change** to "Error: …" and focus on the boxed list ("There is a problem", then each error as a link); no second announcement (it is a group, not an alert). After choosing a file: "1 file chosen." (polite). On success: the new page title "Submission received", then the `h1`, then the reference.

**Goes wrong, and the one-line recovery.**

| Symptom | Recovery |
| --- | --- |
| Certificate warning or "page not found" | Wrong host: use `https://lakeforest.localhost:<port>`, accept the certificate once |
| Browser says "connection reset" or the page spins after a large file | The over-cap case (gap 27). Reload the form and attach a file under 1 MB |
| Choosing a file shows nothing | The file control is on `w2.4-scanner` only; on `main` skip step 4 and say the attachment arrives with the integration |
| "This form was updated while you were filling it in" | A new form version was published: submit once more, your answers are kept |
| Submit gives "Something went wrong" / a 5xx page | The database is down or the app was restarted: `bin/status.sh`, restart `serve-app.sh`, re-run the provisioner |
| The reference is not shown | Do not resubmit: look in the staff queue for it (flow 3). Sending twice cannot register twice (one-time key) |

---

## F3. Staff review, with MFA and an audited decision  **[main]**

**Who and where.** Rae Reviewer (`staff_reviewer`). Signed out, desktop browser. The application is the one from F1, or the provisioned `E2E Owned Coffee LLC`.

| # | Where | Do | The screen must show | One next action |
| --- | --- | --- | --- | --- |
| 1 | `/staff/sign-in` (any `/staff/…` address sends a signed-out visitor here) | Open it | Header "City of Lake Forest" / "Staff review"; `h1` **Staff sign in**; "Sign in with your work email. You will be asked for a code from your authenticator app next."; fields **Email**, **Password** | Enter `reviewer@e2e.lakeforest.test` and the password; **Sign in** |
| 2 | same page, second step | (it appears by itself) | `h2` **Enter your verification code**; "Open your authenticator app and enter the 6-digit code for {email}."; focus is in the **Verification code** box; tab title "Verification code - …" | Type the current code; **Verify** |
| 3 *(show the MFA wall, 20 seconds)* | in a second tab, `/staff/submissions` **before** step 2 | Open it | You are sent back to sign-in: a password alone does not reach the console | Close the tab |
| 4 | `/staff/submissions` | (lands here after Verify) | Left rail with **Applications**; `h1` **Applications**; a filter row (**Form**, **Status**); the hint "Use the up and down arrow keys, or J and K, to move between applications. Press Enter to open one."; a table captioned "Applications, newest first" with **Business**, **Status**, **Submitted**; right pane "Select an application from the list to review it." | Press the Down arrow, or click the business's name |
| 5 | same, right pane | (the application opens beside the list, the list stays) | The business name as a heading; the status pill ("Received") and "Reference {REF}"; facts (Business, Form "…, version 1", Submitted, Submitted by); an **Application** section with the answers; **Documents** ("No documents were attached." or the file, "Awaiting virus scan" then "Clean" and a **Download** link); **Decision**; **History** ("Application received") | Choose **Request more information** (or **Accept**) |
| 6 | same, Decision | Press **Request more information** | A small form "Request more information": "The application will be marked “More information needed”.", a **Note (optional)** box ("Only staff can see this note. It is kept in the application history."), **Confirm decision**, **Cancel**. Focus is in the note box | Type "Please attach a current certificate of insurance." then **Confirm decision** |
| 7 | same | Confirm | "Saving your decision…", then **"Decision recorded: More information needed."**; the status pill and the list row change; **History** now has "Rae Reviewer asked for more information (was Received)" with the time and the note | This is the audit trail on screen. Point at it |
| 8 *(the audit row itself, if asked)* | a database console | `select action, before, after from audit_event where entity_id = '{submission id}' order by id;` | A row whose `after` status is `needs_info` and whose `before` is not | n/a |
| 9 | right pane | Sign in as `viewer@e2e.lakeforest.test` in a private window | The same application with **no** decision buttons: "You can read applications but not decide them. Ask a reviewer or an administrator to decide this one." | Close the window |

**Screen reader, key moments.** Step 2: focus is placed in the code box and the title changes, so the second step is announced as a new page state. Step 4: the table is announced with its caption and size; the list's own status line says "{n} applications." Arrow keys move the row without losing the right pane. Step 5: **focus moves to the application's heading** and it is read. Step 6: focus moves into the note box, the form is a labelled region ("Request more information"). Step 7: after focus settles on the heading, **"Decision recorded: More information needed."** is announced (polite). A wrong code produces an alert, focused, with "Go to verification code".

**Goes wrong, and the one-line recovery.**

| Symptom | Recovery |
| --- | --- |
| "That code didn't work" | Wait for the next 30-second code and enter it once; a used code is refused |
| Locked out after several wrong codes | Re-run `tests/E2eProvision` (clears lockouts and issues a new TOTP secret; re-enter it in the authenticator) |
| Queue says "No applications yet" | Run F1 first, or the provisioner (it creates one `submitted` application) |
| "Application not found" | The link was copied from another run: click the row in the list |
| "Your decision was saved, but we couldn't refresh the page. Reload to see it." | Reload; the decision is stored |
| "We couldn't confirm whether your decision was saved… Your note will be kept." | Reload the application and check History before retrying |
| Session ended mid-demo | The page sends you to sign-in with "Your session ended…": sign in again, your unsent note comes back |
| Document shows "Awaiting virus scan" and no Download | The scanner process is not running (section 0). Start it, wait a few seconds, reload. **[Documents and the download exist only after integration: `w2.4-scanner` and W2.6]** |

---

## F2. A migrated business claims its record and updates it  **[after integration: `w3.2`, behind W1.1b]**

**Who and where.** Ada Admin (or Rae Reviewer) on the staff side; then the owner in a clean browser profile. The record is `E2E Unclaimed Consulting` (source "migration", no account). **Check it has a contact email before the demo:** without one the card says "There is no contact email on record, so there is nowhere to send an invitation."

| # | Where | Do | The screen must show | One next action |
| --- | --- | --- | --- | --- |
| 1 | `/staff/submissions`, signed in | Filter **Status** to the accepted state (the form's own word, "Registered"), click the application for the business | The application's right pane | Choose **Business record** (a link beside "Business" in the facts). This needs an accepted application for that business: the e2e provisioner on `w3.2` makes one; if there is none, the one acceptable typed address is `/staff/businesses/{id}` from the accounts file |
| 2 | `/staff/businesses/{id}` | (it opens) | `h1` the legal name; "Not yet claimed · record source: …"; facts (Doing business as, Contact name, **Contact email**, …); a **Claim invitation** card: "Make a one-time link, valid for 24 hours, for **{email}**. It is put in the outbox, not sent to an inbox: whoever looks after the outbox passes it on…" | **Send claim invitation** |
| 3 | same | Press it | "Making the invitation…", then the status: **"The invitation link for {email} is ready in the outbox. It has not been emailed: whoever looks after the outbox passes it on. The link works until {time}. A new link can be made in about 10 minutes."** The button stays greyed for 10 minutes | Say plainly: this build writes a file; a real mailer is a pilot item |
| 4 | the outbox directory | Open the newest `*.json`; copy the line that starts `https://lakeforest.localhost…/account/claim?token=` | Subject "Claim your business record: {name}"; the link on its own line | Paste it into a **clean profile** (no staff session) |
| 5 | `/account/claim?token=…` | (it opens) | `h1` **Claim your business**; "You have been invited to claim **{name}** in your own account, so you can keep its details up to date."; **New password** ("At least 12 characters."), **Confirm password** | Type a 12+ character password twice; **Create account and claim** |
| 6 | `/account` | (lands here) | `h1` **Your account**; "Signed in as {email}."; **Your businesses** listing the name with **Edit details**; **Your applications** | Press **Edit details** |
| 7 | `/account/records/{id}` | (it opens) | A read-only fact list (legal name, contact email) and a form "Contact and address" | Change **Phone**; **Save changes** |
| 8 | same | Save | The page reloads with **"Your changes are saved."**, focus on that line | Back to the staff tab, reload the business page: it now reads "Claimed by its owner" |

**Screen reader, key moments.** Staff step 3: the status line is a polite live region, so the outcome is read without moving focus; a failure takes focus and reads first. Claim page: a password mismatch gives a boxed list first, title "Error: Claim your business", each item a link to its field. Step 8: focus lands on "Your changes are saved." and it is read. Nothing announces the successful claim itself (spec gap, section 3 item 4).

**Goes wrong, and the one-line recovery.**

| Symptom | Recovery |
| --- | --- |
| "This link has expired or has already been used" | A claim link works once for 24 hours: make another (wait 10 minutes after the last one) |
| "An invitation was sent to this business recently…" | The 10-minute cooldown: the first link still works, use it |
| Card says "This business has already claimed its record." | Pick another unclaimed business, or re-provision |
| No file appears in the outbox | The app was started without `Mail__OutboxPath`, or you are looking at another run's directory: `ls $WORK/outbox` |
| "You already have an account with this email address. Sign in first…" | The mailbox was claimed in an earlier run: use the owner's sign-in (`owner@e2e.lakeforest.test`) and open the link again |
| Sign-in says "Email or password is incorrect." | Retype both; the sentence is the same for a wrong password and an unknown email by design |
| Claim page works but the footer says "Questions about this form?" | Fixed in the shell on `main`; seen only if the served build predates it |

---

## F4. The second form type, through to a decision  **[main]**

**Who and where.** An anonymous visitor, then Rae Reviewer. The form is `/register/home_occupancy`, "Home Occupancy Self-Certification". Nothing on the page is specific to it: it is rendered from the stored form.

| # | Where | Do | The screen must show | One next action |
| --- | --- | --- | --- | --- |
| 1 | `/register/home_occupancy` | Open it | `h1` **Home Occupancy Self-Certification**; the lede (see section 3, item 2); sections Business information, Home location, Contact, **Self-certification** with four checkboxes | Press **Submit** with the boxes unticked |
| 2 | same | (empty submit) | The "There is a problem" list; the four unticked certifications each appear as an error: a required checkbox is an error | Tick all four, fill the rest, **Submit** |
| 3 | same | Submit | **Submission received** and a reference | Switch to staff |
| 4 | `/staff/submissions?form=home_occupancy&status=submitted` (or the Form filter) | Signed in as Rae | The new application at the top of the list, status "Received" | Open it, **Accept** |
| 5 | right pane | **Accept**, then **Confirm decision** | **"Decision recorded: Certified — letter issued."** (on `main`) or **"…Certified."** after integration; the pill matches | Stop. There is no letter: do not offer one (section 3 item 2) |

**Screen reader and recoveries.** As F1 steps 1 to 3 (the checkbox errors name each certification) and F3 step 7. Recoveries: as F1 and F3.

---

## F5. A full export  **[after integration: pages `w3.2`, worker `w5.3`]**

**Who and where.** Ada Admin (`staff_admin`); only an administrator is offered the button and the download. The export is **one ZIP** holding `businesses.csv`, `submissions.csv` and `manifest.csv`.

| # | Where | Do | The screen must show | One next action |
| --- | --- | --- | --- | --- |
| 1 | any staff page, signed in as Ada | Look at the left rail | Rail items **Applications** and **Data export** | Press **Data export** |
| 2 | `/staff/exports` | (it opens) | `h1` **Data export**; the lede "A full copy of this organisation's business records…"; **Request export** (and two one-option dropdowns, "What to export" and "Format": see section 3 item 1); a list "Exports" ("No export has been requested yet…" on a fresh database) | Press **Request export** |
| 3 | same | Press it | Status line: **"Export requested. It is queued and will be listed here as Ready to download when it is done."**; a row "Full export (CSV) · Waiting to start · requested {time}", then within a few seconds "Being prepared" | Wait: the page refreshes itself every few seconds |
| 4 | same | (about 5 to 30 seconds) | The row becomes **Ready to download**, with a row count and "available until {time}", and the status line says "The export is ready to download." | Press **Download CSV** (the file is a ZIP: section 3 item 1) |
| 5 | the downloaded file | Open it | `portico-export-{id}.zip` containing `businesses.csv`, `submissions.csv`, `manifest.csv`, each UTF-8 with a byte-order mark; `manifest.csv` gives the count of each file | Open `businesses.csv` in a spreadsheet; the first column is `id`, then `legal_name` |
| 6 | (as Vera Viewer) | Open `/staff/exports` | The list, **no** Request button, no download link: "Only an administrator can request or download an export…" | n/a |

**Screen reader, key moments.** The status line is a polite live region: "Requesting the export…", "Export requested…", then "The export is ready to download." when watched to the end. The list is never itself live. The Download link's name is "Download CSV"; a refusal moves focus to a boxed message.

**Goes wrong, and the one-line recovery.**

| Symptom | Recovery |
| --- | --- |
| Row stays "Waiting to start" for more than a minute | The scanner process (which hosts the export worker) is not running: start `--role scanner`. After 15 minutes the job is marked "it was never started" and a new request is allowed |
| "Too many exports have been requested recently; try again in about N hours" | Three exports in 24 hours, failures included. Re-provision the database; do not rehearse more than twice |
| "An export is already in progress…" | One at a time is by design; the open one is in the list |
| Download says "This export has expired. Request a new one." | A finished export can be downloaded for **one hour**: request another |
| "…opened as many times as it allows…" | Five downloads per export: request another |
| Row says "Failed: …" | Request a new one; if it fails twice, show the recorded proof (supervisor decision 11d, option B) |
| Page shows "The export page needs JavaScript" | JavaScript is off in this browser: turn it on, reload |

---

## F6. The public form under a screen reader  **[main]; the file field [after integration: `w2.4-scanner`]**

**Who and where.** A presenter with a screen reader running (VoiceOver on a Mac, or NVDA on Windows), on `/register/commercial_registration`, then `/register/home_occupancy`. Audio must reach the room. Keyboard only: do not touch the mouse.

| # | Do | What the screen reader says (and what is on screen) | One next action |
| --- | --- | --- | --- |
| 1 | Load the page | Title "Business Registration Form - …", the landmark main, heading level 1 "Business Registration Form", the lede, **"All fields are required unless marked optional."** | Tab |
| 2 | Tab once | "Skip to main content" first, then the first field: "Legal business name, edit text, required" | Press Enter on the skip link only if showing it |
| 3 | Tab through the form | Each field announces its **label**, its **hint** and **"required"** or "Optional."; the selects announce their options; the date field says "For example, 2026-03-14." | Reach **Submit** |
| 4 | Press **Submit** empty | The title becomes **"Error: Business Registration Form"**; focus lands on the boxed list: **"There is a problem"** then each error as a link; nothing is read twice | Press Tab to the first link, then Enter |
| 5 | Follow a link | Focus moves **into the field**; it reads its label, "invalid entry", and its message ("Error: …") | Type a value |
| 6 | Choose a file **[after integration]** | "1 file chosen." then, on a problem, the sentence for it ("Choose a smaller file." etc.) | Submit |
| 7 | Submit a valid form | New page title "Submission received", heading "Submission received", the reference read out | Done |

**Goes wrong, and the one-line recovery.**

| Symptom | Recovery |
| --- | --- |
| Nothing is read after Submit | The new page announces by its title: press the screen reader's "read title" key; if still silent, the screen reader lost focus: Tab once |
| The reader reads the error list twice | Not expected (the list is a group, not an alert): refresh and retry; report it |
| Dictation of the reference is hard | Say it letter by letter, it contains only letters, digits and hyphens |
| The room is noisy | Do F6 first thing in the morning or last, never in the middle |

---

## 3. Where the built screen contradicts a spec, ranked by how visible it is in the room

Ten, at most. Each is **Fix before 8 Dec** (it breaks a step in the walkthrough or says something false on screen), **Can wait** (it is real but not seen in the script), or **Work around** (the script avoids it).

| # | Flow, screen | What is built | What the spec says | Verdict |
| --- | --- | --- | --- | --- |
| 1 | **F5, `/staff/exports`** (`w3.2`, `staff-exports.js`) | Two dropdowns with one choice each ("What to export", "Format"); the link says **"Download CSV"** and the row **"Full export (CSV)"** but the file is a **ZIP**; the count reads **"N rows"**; no description of what the file holds; failure words keyed on codes that do not exist | `surface-export.md`: no dropdowns; "Download export (ZIP)"; "{N} records"; a "What you will get" card; the six real failure codes | **Fix before 8 Dec** for the dropdowns and the "Download CSV" label (the audience sees both); the rest can wait. Recorded as post-integration slice W3.3 by the supervisor: if the date holds, pull the two visible ones forward |
| 2 | **F4, first screen and result** (`main` seed) | The form's lede says "On acceptance the City issues a business registration letter"; the accepted status reads **"Certified — letter issued"**. No letter exists | W8 ux 5 and decision 1: relabel to "Certified", say nothing about a letter | **Fix before 8 Dec** by merging the seed change already on `w2.4-scanner` (it carries "Certified" and the new lede); until then the presenter must not read the lede or the status aloud |
| 3 | **All flows, data** | Names the audience reads: "E2E Owned Coffee LLC", "E2E Unclaimed Consulting", `admin@e2e.lakeforest.test`; passwords `E2e-…` | `DESIGN-DIRECTION` section 1: a demo a buyer reads as a product | **Fix before 8 Dec**, cheaply: a demo seed with presentable synthetic names. No spec needed; it is data, and the provisioner is the only owner |
| 4 | **F2, claim success** | The claim ends on `/account` with no message; nothing says it worked | `surface-claim-invite.md` D4: a focused notice "{Business name} is now on your account." | **Can wait**; the presenter says it. The business appears in the list, which is evidence enough |
| 5 | **F2, staff step 3** | The honest "ready in the outbox. It has not been emailed" line (correct) | Same, and PILOT-READINESS gap 12 | **Work around**: name it as designed. The seam is the person who reads the outbox |
| 6 | **F1/F6, form, email help text** (`main` seed) | The Email field says "We use this to send your confirmation and to invite you to manage your registration." No confirmation is emailed | W8 ux 6: say what is true | **Fix before 8 Dec** by the same seed merge as item 2 (it reads "The City may use this to contact you about your registration.") |
| 7 | **F3, every staff screen** | The command bar has no signed-in name; with three staff users on one laptop the room cannot see who is acting | W8 ux 7, `surface-business-followups.md` section 4 (the shell half is on `main`; W4's one-line change is not) | **Can wait** if the presenter names the user; cheap to fix (one call) if W4.3 has time |
| 8 | **F3, the filter and the pill** | With "All forms" selected the Status filter reads "Submitted" while a row's pill reads "Received" (the form's own word) | `surface-business-portal.md` section 2 notes the disagreement; flow 3 is not respecified | **Work around**: select the form first, and the filter uses its words |
| 9 | **F2, owner sign-in and portal** | "Email or password is incorrect."; a "Needs more information" application gives the owner no way to act; "Sent" for the date staff call "Submitted" | `surface-business-followups.md` sections 1 to 3 | **Can wait**; the script never shows an applicant's list in a state needing action |
| 10 | **F1, oversize upload** | A post over 56 MB can end in a connection reset with no page; the pre-check is not built | `surface-upload-precheck.md` (W2.10) | **Work around**: files under 1 MB; never demonstrate a large file. If the room asks, say what is coming and show the spec |

Not a contradiction but the biggest single risk to every row above: the scanner process (documents, exports) and the outbox (claims) are separate things that have to be started by hand, and **nothing on screen reports that one is missing** (section 0).

## 4. What this walkthrough does not know

- It is read from code and from the e2e specs. A first dry run on a served build will find steps that differ; send the differences back and this file is corrected.
- The words quoted for `w2.4-scanner`, `w3.2` and `w5.3` are those branches as of the commit read; branch commits may move before 8 Dec.
- Which business has a contact email, and an accepted application, in the provisioned data (flow 2 steps 1 and 2) and exactly how the provisioner names things after the W2.5 and demo-seed changes.
- Screen-reader speech is derived from the markup and the spec checks, not from listening. Flow 6 on a real screen reader is `PILOT-READINESS` gap 16 and still needs a person.
