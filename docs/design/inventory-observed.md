# Component inventory, as observed (draft, input to frontend-architect)

Observed on `w3.2` (f734b1f; source identical to e725734, `git diff` shows no `src/` change between them). Stylesheets read:
`portico.css` (shared, 245 lines), `staff.css` (console only, 109), `business.css` (portal only, 23). Colours quoted are the token
values in `design/portico-tokens.json`. Ratios are computed with the WCAG formula `Wcag.Contrast` uses, not estimated.
Anything marked **(rendered)** was drawn in headless Chromium from the w3.2 stylesheets, not inferred.

## 1. Scale in use (there is no stated one)

| Axis | Values in the stylesheets | Where it is inconsistent |
| --- | --- | --- |
| Type, rem | 0.8125 (status, row-sub, table head), 0.875 (table caption), 0.9375 (hint, org, apps meta), 1.0625 (body, lede, h3), 1.25 (h2, site-title), 1.5 (reference), 1.75 (h1). Line height 1.55 body, 1.25 headings | Three small sizes (0.8125 / 0.875 / 0.9375) where two would serve. h3 is the same size as body (differs by weight only). h2 is 1.18x body: a weak step |
| Weight | 400, 600 (labels, buttons, status, field-error), 700 (headings, `.ref`, current nav) | none |
| Space, rem | 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2 (a 0.25 rem step) | Off-grid inside controls and cells: 0.05, 0.15, 0.35, 0.4, 0.55, 0.6, 0.65 |
| Field gap | `.field` 1.25; inside `.stack` 1.0 (`.stack > .field {margin-bottom:0}` plus `* + *` 1rem) | Register form 1.25, portal Claim and sign-in 1.0, portal Record 1.25 (fieldset, not `.stack`) |
| Radius | 0.25 controls, 0.375 cards and panes, 999 pill | none |
| Border | 1px card, 2px input and secondary button, 3px error summary and focus ring, 4px notice bar / rail bar / header rule | none |
| Depth | none. No shadow anywhere. Flat is the house style | none |
| Card padding | `.card` 1 / 1.25; `.pane` 1; `.signin` 1.5; `.decision-form` 0.75; `.state` 1 | Five paddings for one "bordered box" |
| Measure | `.wrap` 44rem (public chrome); `.card--narrow` 28rem; `.signin` 26rem; `.record-form` 36rem; **console `main` has no max width** | Portal pages in the console shell run edge to edge. At 1440 px the lede is about 150 characters wide **(rendered)** |

## 2. Components

States: D default, H hover, F focus-visible, A `:active`, X disabled / aria-disabled, B busy, E error. A dash means "styled nowhere".
No component in any sheet has an `:active` (pressed) state.

### Shared: `portico.css`

| Component | States styled | Tokens | Notes |
| --- | --- | --- | --- |
| `.skip-link` | D, F (gold ring, 6.21:1 on navy) | surface, ink, gold | fine |
| `.site-header`, `.org`, `.site-title` | D | ink, surface, gold (4px rule) | `.site-header--console` is emitted by `_Layout` and has **no rule** (dead modifier) |
| `.shell-*`, `.command-bar`, `.command-search`, `.account`, `.account-name` | D, H (button: white outline fills white), F (white ring, 16.52:1 on ink) | ink, surface | staff only today; the portal uses `.shell-header` and `.account-name` for the signed-in email |
| `.rail`, `.rail-link` | D, H (underline), F, current (`aria-current`: bold + 3px bottom bar, 4px left bar at 56rem) | accent, ink, border | `ul` does not wrap: overflows at 320 px with 200 % text (rendered: scrollWidth 378 of 320) |
| `a` | D, H (thicker underline), F | accent | `a.button` keeps the underline (no `text-decoration:none` on `.button`) |
| `.button` | D, H (ink fill), F, X (`[disabled]`, `[aria-disabled]`), B (cursor only) | accent, accent-contrast, ink, muted, base, border | **Cascade defects, see 3.1 and 3.2** |
| `.button--secondary`, `.button--quiet` | H | ink, surface, accent | **Overridden by `.button`** (same specificity, `.button` is later). They render as primary **(rendered)** |
| `.status` | D, forced-colors | ink, surface | a word in an outlined pill, 0.8125 rem. One look for every status |
| `.state`, `--loading`, `--error` | D (dashed), loading (solid, muted), error | border, muted, error, error-surface | `--error` is **never used**. A failed state is drawn as plain `.state` (`Submissions.cshtml:13`) |
| `.notice` | D, F (accent ring) | accent, surface | **an empty `<p class="notice">` draws an empty bar** (Business, Exports) **(rendered)** |
| `.error-summary` | D, F (error ring), link (error) | error, error-surface | three markup patterns, see 3.4 |
| `.card`, `.card--narrow`, `dl.facts` | D | surface, border | promoted from the two sheets in W3.2; staff `.pane--detail dl.facts` margin override remains in staff.css |
| `.field`, `label`, `.hint`, `.field-error`, `.check` | D, H (border ink), F (accent border + ring), E (error border, error-surface fill, bold error text) | border, ink, accent, error, error-surface, muted | no X (disabled) style for inputs; no read-only style |
| `.stack`, `.actions`, `.toolbar`, `.lede`, `.reference`, `.visually-hidden` | D | muted | utilities |

### Console only: `staff.css`

| Component | States | Notes |
| --- | --- | --- |
| `.signin` | D | a card (26rem, padding 1.5, margin 2rem auto): near-duplicate of `.card.card--narrow` (28rem, 1 / 1.25) |
| `#signout-alert .error-summary` | D, F (surface ring on ink) | the only error treatment drawn on the navy bar |
| `.split`, `.pane`, `.pane--list`, `.pane--detail` | D, sticky at 56rem | `.pane` is a third bordered-box padding (1rem) |
| `table.queue`, `.row-link`, `.row-sub`, `tr.is-selected` | D, H (underline), selected (4px bar + underline + `aria-current`), forced-colors | status cell is `.status` |
| `.docs`, `.history`, `.decision-*`, `.unsent-note`, `.meta`, `.more` | D | `.docs li`, `.history li`: ruled list rows |
| `.meta` | D (muted) | **needed on the portal and the export list; lives in staff.css only** |
| **`ul.exports` (export list)** | **none** | the class is emitted by `staff-exports.js` and no sheet styles it: browser bullets, run-on line **(rendered)** |

### Portal only: `business.css`

| Component | States | Notes |
| --- | --- | --- |
| `.account-nav` (+ `a[aria-current]`) | D, current (bold, no underline, 3px accent bar), F | duplicate of the rail, see 3.3 |
| `.businesses`, `.apps`, `.ref`, `.apps .meta`, `.apps .status` | D | ruled list, rows 0.75 rem; `.apps .meta` is a copy of staff `.meta` plus `display:block` and 0.9375 rem |
| `.record-form`, `fieldset`, `legend` | D | legend is 1.0625 rem / 700: the same size as body, so the form's section heading does not read as one **(rendered)** |
| `.page-actions` | D | `margin-top:1.25rem`; near-duplicate of `.actions` / `.decision-actions` |

### Partials

| Partial | Used by | Notes |
| --- | --- | --- |
| `_Layout` (public and console chrome) | everything | console branch draws the rail only when `Rail` is set; the portal sets none |
| `_Field` | Register form only (takes a schema `FieldViewModel`) | portal Claim, Sign-in, Record **hand-write the same field**, minus the `visually-hidden "Error: "` prefix and the hint wiring |
| `_AccountHeader` | portal pages | the portal's own nav, see 3.3 |
| `_ApplicationList` | `/account`, `/account/submissions` | stacked spans: ref, form, "Sent", "Decided", status pill |

## 3. Duplicates and near-duplicates, ranked by what a buyer sees on 8 Dec

| # | Duplicate | Where | Visible in the demo because | Verdict |
| --- | --- | --- | --- | --- |
| 3.1 | **Secondary and quiet buttons render as primary** | `portico.css:136-139` against `:222-235` | F3 decision buttons (`staff.js:1014`: "Accepted" is `button`, the rest `button--secondary`), "Try again", "Clear filter", the portal's **Sign out**, "Show more": every button on the page is a filled cobalt button **(rendered)**. There is no hierarchy on any screen with two actions. Same defect on `main` | **Bug, fix first.** Move the variants and the disabled rule after `.button:hover` (request R1) |
| 3.2 | **A busy button under the pointer is unreadable** | `portico.css:141` against `:235` | Every `data-once` form (Claim, Sign-in, Record) and the export request. `.button:hover` (0,2,0) beats `.button[aria-disabled]` (0,2,0) by order: the label "Saving..." goes muted grey (#475467) on navy: **2.15:1** **(rendered, same specificity and order)** | Same fix (R1) |
| 3.3 | **Two navigations** | `.account-nav` (`business.css:4-7`, `_AccountHeader`) against `.rail` / `.rail-link` (`portico.css:104-117`) | Staff console and portal are both on screen in the demo. Rail: ink text, no underline, bar on current. Portal: accent underlined links, current is bold with a bar | Reuse `.rail-link` inside `.account-nav` (request R6). The partial exists because the rail marks `aria-current` by path prefix and every portal path starts `/account` |
| 3.4 | **Three error summaries** | Register: `h2` "There is a problem", `role=group`. Portal: `div role=alert`, no heading. Staff JS: `div role=alert` + "Go to ..." links; sign-out slot override in staff.css | One look (same class), three structures. The portal summary opens with a plain sentence and no title | Deferred to NOTES (W8 triage #10). Visual is already one component; do not unify the markup before the demo |
| 3.5 | **Status shown four ways** | `.status` pill (queue, applicant list); plain word + `.meta` (export list, `staff-exports.js:83-87`); `.meta` sentence ("Not yet claimed", Business page); "Accepted" (queue select, `DEFAULT_LABEL`) against "Certified" (applicant label, seed) | Export list is the F6 screen. The applicant sees "Certified", the reviewer "Accepted" | One component, six kinds (request R3). Wording is W2.5's; the queue keeps its plain pill so flow 3 is untouched |
| 3.6 | **Message blocks: `.notice` / `.state` / `.error-summary`** | `.state[role=alert]` is used as an error (`Submissions.cshtml:13`); `.state--error` exists and is unused; `.notice` is both a success note and a live-region slot | Empty `.notice` stubs on Business and Exports **(rendered)**; a nested dashed `.state` inside a `.card` on `/account` | `.notice:empty` collapse (R2); `.card > .state` flat (business.css); stop using `.state` for errors (page owner) |
| 3.7 | **Bordered box, five paddings** | `.card`, `.pane`, `.signin`, `.decision-form`, `.state` | Low: they sit on different screens | Leave. Name `.card` as the one for new surfaces |
| 3.8 | **Ruled list rows, three paddings** | `.apps li` / `.businesses li` 0.75; `.docs li` 0.5; `.history li` 0.6 | Low | Promotion candidate `.ruled`, post-demo |
| 3.9 | **Secondary text classes** | `.meta`, `.hint`, `.lede`, `.row-sub`, `.apps .meta`, `.file-status`: all muted | Low (all 7.04 to 7.69:1) | `.meta` to portico.css (R4); delete `.apps .meta` colour |
| 3.10 | **Hand-written fields** | Claim, Sign-in, Record against `_Field` | Field errors on the portal lack the "Error:" prefix a screen reader gets on Register | Promotion candidate: `_TextField` partial. Post-demo; for now the page owner adds the prefix |
| 3.11 | **Action rows** | `.actions` gap 0.75; `.decision-actions` gap 0.5; `.page-actions` margin-top 1.25 | Low | Leave |
| 3.12 | **`<link rel=stylesheet>` in `<body>`** on every page | all pages | none seen; the header paints before the second sheet on a slow link | Leave. `_Layout` has no head slot; the cost of adding one touches every page |

## 4. Promotion candidates (a rule that lives in one sheet and is needed elsewhere)

| Rule | Now in | Needed by | Risk to flows 3 and 4 |
| --- | --- | --- | --- |
| `.meta` (muted) | `staff.css:85` | portal, export list, Business page | none (identical declaration) |
| `.notice:empty` | `staff.css:27` (`#announce` only) | `#invite-status`, `#export-status` | none: `#announce` keeps working; a collapsed rather than `display:none` element stays in the accessibility tree, so the live region still announces |
| status kinds | nowhere | applicant list, export list, Business page | none: additive, no existing element carries the classes |
| `.card > .state` flat | nowhere | portal home | none: business.css only |

## 5. Dead or unreachable rules

`.state--error` (never emitted). `.site-header--console` (emitted, no rule). `.button--secondary` and `.button--quiet` colours
(overridden, see 3.1). `ul.exports` (emitted, no rule).
