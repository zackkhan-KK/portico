# Surface spec: the file size pre-check and the 413 page (public form, PILOT-READINESS gap 27)

W9, 27 Nov. Status: ready for dispatch to W2.10. Docs only; no shell, CSS or token change is needed. Flow: **F1** (a resident registers),
and the flow 6 screen-reader pass, where a dead end is worse than anywhere else.

Baseline read: `w2.4-scanner` (the file control and the 413 page are built there; `main` has neither yet, so this lands after that merge):
`Pages/Shared/_Field.cshtml`, `Pages/Register/Form.cshtml(.cs)`, `Web/Assets/portico.js` (file-control block), `Web/Assets/portico.css`
(`.file-state`, `.file-status`, `.file-list`, `.file-bad`), `Web/RequestTooLargeGuard.cs`, `Features/Public/Attachments/AttachmentChecker.cs`,
`tests/e2e/public-attachments.spec.ts`.

## 1. The problem and the job

A registrant chooses files that together are too large. The browser sends them anyway; the server answers 413 without reading the body; the
unread bytes can make the connection reset before the answer arrives, so the registrant sees "connection reset" and nothing else (gap 27).
W2 is adding (a) a bounded drain so the 413 page arrives and (b) the pre-check below, so in the normal case **nothing too large is ever sent**.

Job of this surface: **tell the registrant, before they submit, which file is too large and what to do, and send nothing until it is fixed;
and when a too-large post still reaches the server, give them a page that says what happened and how to get back.**

## 2. What is built today and what changes

| Built on `w2.4-scanner` | Gap | Change (id) |
| --- | --- | --- |
| On choosing files, `portico.js` lists each file with its size, marks one that is empty or over the per-file limit (`.file-bad`), sets `aria-invalid="true"` on the input and adds the status element to `aria-describedby`; "too many" is said in the status | It **does not stop the post**. A registrant who ignores it still sends 60 MB | **P1** block the submit |
| One limit: per file (`data-max-bytes`) and count (`data-max-files`) | No check on the **total**, which is what the 413 is about. A form can have several file fields, and a tenant schema may raise the count | **P2** total check |
| Problems are text inside the status and list only | Not in the error summary a registrant meets on every other failure, so a blocked submit would be silent | **P3** summary on a blocked submit |
| `.file-state` is `aria-live="polite"` and holds both the status and the whole list | A change re-reads the list; with 5 files it is noisy | **P4** live region is the status line only |
| 413 page: "Nothing was saved. The most we can accept in one go is 56 MB..." and "Back to the form (it starts a blank form...)" | States per-file numbers that can be false for a form that allows less; the way back is only a blank form, while the browser's Back button usually keeps what was typed | **P5** words and way back |

Nothing else changes: the server still checks everything again (type, empty, size, count); the pre-check is a courtesy, never the authority.

## 3. The limits and where the page gets them

| Limit | Value today | Source | Used by |
| --- | --- | --- | --- |
| One file | 10 MB, or less when the form's schema narrows it | `AttachmentRules.MaxBytes` -> `data-max-bytes` on the input (built) | P1, per-file words |
| Number of files in a field | 5, or the schema's | `data-max-files` (built) | P1, too-many words |
| **All files in one send** | The post cap: 56 MB (`FormModel.PostLimitBytes`) | **New:** `data-max-total` on the `<form>`, in bytes, written by the server from the same constant the guard uses (one source, never retyped in script). The pre-check stops at that figure **minus 256 KB** (the room the answers and the form's own fields can take), so a pre-check pass never becomes a server 413 | **P2** |

A person never sees "56 MB minus 256 KB". The words give the cap the 413 page gives: **56 MB**. The 256 KB headroom is silent.

**Units and rounding (one rule, client and server).** Sizes under 1 MB read in KB, rounded; from 1 MB in MB with one decimal, trailing `.0`
dropped. **A size over its limit is always rounded up**, so it never reads equal to the limit: a 10.04 MB file is "10.1 MB" against "10 MB", not "10 MB". The helper
`size()` exists in `portico.js`; the server's `FormatSize` is its twin and has the same rule.

## 4. The pre-check: states, one file field

Inline, under the file input. The field is the existing `.field`: label, hint (`id-hint`), input, then the file state.

| # | State | When | Status line (the one live region) | List below it | Input |
| --- | --- | --- | --- | --- | --- |
| 1 | **Empty** | Nothing chosen | blank | empty (hidden) | the hint says what goes here (built: "PDF, JPEG or PNG files. Up to 5 files, 10 MB each.") |
| 2 | **Chosen, fine** | All files within limits | `{n} file chosen.` / `{n} files chosen, {total size} in all.` | one line per file: `{name} ({size})` | no `aria-invalid` |
| 3 | **A file is too large** | A file exceeds `data-max-bytes` | `{k} of {n} files cannot be sent. Each problem is listed below.` | every file as `{name} ({size})`; a bad one is in `.file-bad` and starts with a visually hidden `Problem: `. The sentence is in the error container below (section 5), once | `aria-invalid="true"`, `describedby` += error |
| 4 | **A file is empty** | `size === 0` | same as 3 | as 3; the sentence `{name} is empty. Choose a file that has content.` is in the error container | same |
| 5 | **Too many files** | count > `data-max-files` | `You chose {n} files and you can attach up to {m} files. Choose up to {m} files again.` | all files as `{name} ({size})`; none marked individually; the sentence is in the error container | same |
| 6 | **All together too large** | sum of every file input in the form > `data-max-total` less headroom | `The files you chose add up to {sum}. All the files together can be up to 56 MB. Remove some files or choose smaller ones.` | all as `{name} ({size})`; the sum is the problem, not one file; the sentence is in the error container | same on **every** file input that contributed |
| 7 | **Fixed** | New choice with no problem | status becomes state 2; the red goes; a server-reported problem for the old choice is cleared (built) | refreshed | `aria-invalid` removed |
| 8 | **Cleared, optional field** | Choice removed | blank | empty | `aria-invalid` removed |
| 9 | **Cleared, required field** | Choice removed on a required field | `This field needs a file. Choose one.` (built) | empty | stays invalid, with that reason |
| 10 | **Sending** | Valid submit | `Uploading {n} files. Keep this page open.` (built) | unchanged | n/a |

States 3 to 6 can combine (a too-large file inside a too-many set): the status says the most useful single thing in this order: too many, then total, then
per-file; the list still marks every bad file. Only one status sentence is spoken, never a paragraph of three.

### 4.1 The words, in full

| Case | Sentence |
| --- | --- |
| Too large | `{name} is {size}. Each file can be up to {limit}. Choose a smaller file.` |
| Empty | `{name} is empty. Choose a file that has content.` (built, server-identical) |
| Too many | `You chose {n} files and you can attach up to {m} files. Choose up to {m} files again.` (built, server-identical) |
| Total | `The files you chose add up to {sum}. All the files together can be up to {cap}. Remove some files or choose smaller ones.` |
| Status, mixed | `{k} of {n} files cannot be sent. Each problem is listed below.` |
| Status, fine | `{n} file chosen.` / `{n} files chosen, {sum} in all.` |

`{name}` is the file's name as the browser gives it, long names wrap (`overflow-wrap: anywhere`, built). `{size}`, `{limit}`, `{sum}` and `{cap}` follow section 3's rule.
**Ask W2 to make the server's per-file sentence identical** (it now says `{name} is larger than {limit}. Choose a smaller file.`, with no size) so the same file gets
the same words whether the pre-check or the server answers, and so one test pins both.

## 5. Placement, markup and `aria-describedby`

```html
<div class="field field--error" id="field-license-wrap">
  <label for="field-license">Business license</label>
  <p class="hint" id="field-license-hint">PDF, JPEG or PNG files. Up to 5 files, 10 MB each.</p>
  <input type="file" id="field-license" name="f.license" multiple
         aria-invalid="true" aria-describedby="field-license-hint field-license-error"
         data-max-bytes="10485760" data-max-files="5">
  <p class="file-status" id="field-license-status" role="status"></p>      <!-- P4: the only live region -->
  <ul class="file-list" id="field-license-files"></ul>                     <!-- not live -->
  <div class="field-errors" id="field-license-error">
    <p class="field-error"><span class="visually-hidden">Error: </span>contract.pdf is 12.4 MB. Each file can be up to 10 MB. Choose a smaller file.</p>
  </div>
</div>
```

- **One error container, the server's own**: `#{id}-error` (`.field-errors` of `_Field`). The pre-check writes into it, creating it if the page was served with no server error, and removes it when the problem is gone. The input's `aria-describedby` lists the hint then the error, so a screen reader landing on the input hears the label, the hint, then every problem. The list says **which** files (name and size, bad ones marked in `.file-bad` and with a hidden `Problem: `); the container says **what is wrong and what to do**. Each sentence appears once, so nothing is read twice, and the container is what `aria-describedby` points at.
- The status line is `role="status"` (polite, atomic), present and empty from first paint, **outside** the list and the error container. P4 removes `aria-live` from `.file-state`.
- Colour is never the only cue: each problem is a sentence naming the file; the red border and `field--error` repeat it.
- The error container sits **below** the list, directly above the next field, so the problems read in the order: label, hint, input, what you chose, what is wrong.

## 6. A blocked submit (P1 and P3)

On `submit`, **before** the "Uploading…" state, the script rechecks every file input from `input.files` (never from stored state: a browser can change a file between choosing and sending). If any is invalid:

1. `event.preventDefault()`. **Nothing is posted.** The button is not made busy and keeps focus order; the antiforgery token and idempotency key are untouched (the same page is resubmitted later).
2. An error summary is built **in the same shape as the server's**, first in `<main>` before the `h1`, replacing any summary already there:

```html
<div id="error-summary" class="error-summary" role="group" tabindex="-1" aria-labelledby="error-summary-title">
  <h2 id="error-summary-title">There is a problem</h2>
  <ul>
    <li><a href="#field-license">contract.pdf is 12.4 MB. Each file can be up to 10 MB. Choose a smaller file.</a></li>
  </ul>
</div>
```

3. `document.title` becomes `Error: {form title} - {portal title}`; it is restored when the last problem is fixed.
4. **Focus moves to the summary** (`.focus()`). The existing handler for `#error-summary a[href^="#"]` moves focus to the field and scrolls it to the centre.
5. One list item per **bad file** (the server does the same), up to 20, then `and {N} more` as the server's summary does. A too-many or total problem is one item for its field, linking to that input.
6. As each field is fixed its items go; when none are left the summary is removed, the title restored, and **focus is not moved** (the registrant is choosing files).
7. A server error on a page already showing a client summary cannot happen (the page was reloaded); the server summary replaces it.

The submit button stays `Submit`. If the registrant presses it again with the problem unfixed, the same summary is rebuilt and refocused (no stacking).

## 7. Several files and several file fields

- Several files in one field: section 4. The list is the memory of what was chosen; every bad file is marked; the status gives the count of bad ones.
- Several file fields in one form: each is checked on its own (per-file and per-count), and the **total is computed across all of them**. A total problem is attributed to every field that holds at least one file, since removing from any of them fixes it; the summary lists it once, linking to the field with the most bytes.
- A file chosen again in one field changes the total, so all fields re-render their state on any `change` (cheap: no network).
- Drag and drop onto the input uses the same `change` event. Pasting a file from the clipboard is not supported by a plain file input and is not specified.

## 8. Without JavaScript: the server's 413 page, and the per-file errors

Nothing above runs. What the registrant meets:

| Case | What they see |
| --- | --- |
| Files within the 56 MB cap but one is too large or too many | The server re-renders the form with the error summary and each field's errors, **answers kept** (`Values`), the files cleared with the sentence the server already adds: `Choose your files again. Your browser cannot keep them after an error.` Built; unchanged |
| **Total over the cap** | The 413 page (below). The bounded drain (W2.10) makes it arrive |

**The 413 page** (hand-built, no tenant lookup, shared stylesheet, no script; unchanged in structure, new words P5):

| Element | Words |
| --- | --- |
| `<title>` | `Error: Too large to send` (built) |
| `h1` | `What you sent is too large` |
| First paragraph | `Nothing was saved. The most we can accept in one go is {cap}, and what you sent was bigger.` |
| Second paragraph | `The size limit for each file is shown under its file box on the form. Remove or shrink the largest files, then send the form again.` (the numbers 10 MB and 5 files are **dropped**: they are false for a form that allows less) |
| The way back | `To keep your answers, use your browser's Back button. Most browsers keep what you typed, but you will need to choose your files again.` then a link: `Or start a new blank form` to the form's own address (`BackHref`, built). Both on the page: Back is the better route, the link is the fallback when the page was opened fresh or Back does not restore |

Honest limits, stated rather than hidden: the page cannot re-display answers because the server never read the body, so only the browser's Back can; browsers differ in whether they keep typed
values, and none keeps files. The words say "most browsers" and "you will need to choose your files again", both true.

The page is a main landmark with `tabindex="-1"`; as a fresh page load, the screen reader reads the title then the `h1`. It sets `Cache-Control: no-store` (built). It has no header or footer by design (no tenant lookup, so no contact line): acceptable because the registrant is one step from the form that has them.

## 9. Components, and what this asks of whom

Used, all existing in `portico.css` and `_Field.cshtml`: `.field`, `.field--error`, `.hint`, `.file-status`, `.file-list`, `.file-bad`, `.field-errors`, `.field-error`, `.error-summary`, `.visually-hidden`,
`.button`. **No new class and no stylesheet change.** No request to `frontend-architect`.

For **W2.10** (it owns `portico.js`'s file block, `_Field.cshtml`, `Form.cshtml(.cs)`, `RequestTooLargeGuard.cs`): P1 block, P2 `data-max-total` and the sum, P3 the summary,
P4 `role="status"` on the status line only, P5 the 413 words, and the matching server per-file sentence. W9 owns none of those files.

## 10. Keyboard order, focus and what a screen reader says

| Moment | Focus | Heard |
| --- | --- | --- |
| Arrive on the form | Top of page | Title (form title), `h1`; Tab reaches the file input after earlier fields |
| Reach the file input | The input | `{label}`, `{hint}`, and, if invalid, the errors (via `aria-describedby`); `invalid entry` |
| Choose files, all fine | **Stays on the input** | status: `3 files chosen, 4.2 MB in all.` (polite) |
| Choose files, a problem | **Stays on the input** (the browser's chooser returns focus there) | status: `1 of 3 files cannot be sent. Each problem is listed below.` (polite, once). The per-file sentences are read as the input's description when the registrant returns to it |
| Press **Submit** with a problem | **Moves to the error summary** | `Error: {form title}`, `There is a problem`, then the list; each is a link with the file's sentence |
| Activate a summary link | **Moves to the file input** | label, hint, errors |
| Fix it (choose again) | Stays on the input | `1 file chosen.`; the red and the summary entry go |
| Press **Submit** valid | Stays on the button (`aria-disabled`, built) | `Uploading 1 file. Keep this page open.` |
| 413 page (no script, or a bypass) | Top of the new page | `Error: Too large to send`, `What you sent is too large`, the paragraphs, the Back instruction, the link |

No keyboard trap, no timer, no focus theft on a change (a file chosen with the keyboard keeps its place). The summary takes focus **only** on a blocked submit, the one moment the registrant asked to move on.

## 11. Acceptance checks a test can assert

Pre-check (script on):

1. Choosing one 12.4 MB file against a 10 MB limit: the status says `1 of 1 files cannot be sent`..., the error container holds `{name} is 12.4 MB. Each file can be up to 10 MB. Choose a smaller file.` once, the bad file's list line is `{name} (12.4 MB)` in `.file-bad`, the input has `aria-invalid="true"` and its `aria-describedby` includes the hint and `#…-error`. `document.activeElement` is still the input.
2. A file of 10.04 MB reads `10.1 MB` against `10 MB` (rounded up): the size text is never equal to the limit text.
3. Pressing Submit with that file chosen sends **no request** (count requests to the form action: zero), shows `#error-summary` first in `main` (before the `h1`, `role="group"`, an `h2` `There is a problem`), moves focus to it, and sets the title to start `Error: `.
4. The summary's link focuses the file input; choosing a valid file removes the summary entry, the red and `aria-invalid`; with no entries left the summary and the `Error: ` title prefix are gone and focus did **not** move.
5. Six files with a limit of five: status `You chose 6 files and you can attach up to 5 files. Choose up to 5 files again.`; Submit sends nothing.
6. Files whose sizes add above `data-max-total` less the headroom (a form with a raised count): the total sentence appears and names the 56 MB figure; Submit sends nothing. Two file fields that together exceed it: both are marked, the summary lists the total once.
7. An empty file is marked and blocks, with `{name} is empty. Choose a file that has content.`.
8. A valid choice posts as before and shows `Uploading…`; the existing keyboard-only and `pageshow` (Back from cache) tests still pass.
9. Only the status line is a live region: `.file-state` has no `aria-live`; the status has `role="status"`; changing the choice does not re-announce the whole list (the list element is not inside a live region).
10. A 100-character file name wraps at 320 px in the list, the error container and the summary: no horizontal scroll (1.4.10). axe is clean in states 2, 3, 5, 6 and with the summary shown.
11. The client sentence for a too-large file equals the server's sentence for the same file (post it past the pre-check with scripting stubbed and compare): one wording.

Without script, and the 413 page:

12. A post with one too-large file under 56 MB returns the form with the summary, the answers kept, and the sentence `Choose your files again. Your browser cannot keep them after an error.`
13. A raw-socket post over the cap **without** `Expect: 100-continue` receives a complete 413 response (status line and body), not a reset (W2.10's own proof, listed here so it is one checklist).
14. The 413 page: status 413; title `Error: Too large to send`; one `h1` `What you sent is too large`; contains `Nothing was saved` and the cap in MB; **does not** contain `10 MB` or `5 files`; contains the text `browser's Back button` and a link `Or start a new blank form` whose `href` is the form's own address; axe clean; 320 px no horizontal scroll.

Flow 6 (a person, recorded; `PILOT-READINESS` gap 16 already says this needs a person and is unassigned):

15. **Keyboard only:** choose a too-large file, press Submit, land in the summary, follow its link to the input, choose a valid file, Submit: registered. No mouse, no focus lost at any step.
16. **Screen reader (NVDA with Firefox or Chrome, VoiceOver with Safari):** on the file input the problem is read as part of its description; after choosing, the status is spoken once, politely, without re-reading the list; on a blocked Submit the title, `There is a problem` and the first entry are the first things heard; the summary link lands on the input and reads its label and error.
17. **Screen reader on the 413 page** (force it with a raw post): title and `h1` are the first things read; the Back instruction and the link are reachable and read in order; nothing is announced as a status code.
18. **No sighted-only cue:** with colours forced off (Windows high contrast, `forced-colors`) every problem is still a sentence in the list, the error container and the summary.

## 12. Not verified

- How each browser handles focus return after the native file chooser closes (the spec says "stays on the input"; Chromium and Safari do; test Firefox).
- Whether a given screen reader speaks the polite status when the file dialog closes while the chooser had focus; the status text is written to be useful either way, and checks 16 and 17 need a person.
- Whether browsers restore typed values on Back after a 413 page. It is the browser's behaviour, so the words say "most".
- Behaviour on a phone's file picker that returns a size of 0 for a cloud-backed file (reported on some Android pickers). The empty-file sentence would then fire for a file that is not empty; the server rechecks, so the cost is one extra "choose again". Worth a manual check on a real handset.
