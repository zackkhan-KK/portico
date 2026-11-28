# Design direction — Portico

Owner's direction, 26 Nov. Binding on every surface W2, W3, W4 and W5 build.
No frontend existed when this was written, so there is nothing to retrofit and
no excuse for a surface that does not follow it.

Read with `docs/SUPERVISOR-CHARTER.md` §2: a surface that is not in the six
demo flows is not built, however good it would look.

## 1. The direction

- Salesforce-style enterprise navigation and data management.
- Modern Apple-inspired typography, spacing and subtle transitions.
- Selective Liquid Glass treatment, without compromising accessibility.
- Navy, cobalt, white and neutral palette.
- Interactive dashboards with meaningful business metrics.
- Advanced search, saved filters and configurable data tables.
- Split-view application processing.
- Contextual help and guided workflows.
- Responsive layouts, loading states, empty states and error handling.
- WCAG 2.1 AA as promised, with actual accessibility testing.

## 2. Priority

Split-view application processing comes first. It is the staff reviewer's whole
day, it is demo flow F3, and it is the thing a demo makes obvious. Build it
before any dashboard, any animation and any glass.

Then, in order: the public form (F1), the business portal and claim (F2),
the second form type (F4), export (F6), the screen-reader pass (F5).

## 3. Liquid Glass — the rule that makes it shippable

Glass and WCAG 2.1 AA conflict on 1.4.3 (contrast minimum, 4.5:1) because a
translucent surface takes its contrast from whatever is behind it, and that
moves. § 10 of the proposal warrants conformance for the term. An unscoped
glass treatment makes that warranty undeliverable.

So glass is allowed ONLY on chrome that carries no text needing contrast:
the top command bar's backdrop, a drawer or modal scrim, a sticky table
header's backdrop behind a solid fill, a nav rail's backdrop.

Glass is NEVER behind: body copy, form labels, input fields, placeholder or
helper text, validation and error text, table cells, button labels, badge
text, chart labels, or anything a screen reader reads as content.

Required for every glass surface:

- A solid fallback under `@media (prefers-reduced-transparency: reduce)`.
- A solid fallback where `backdrop-filter` is unsupported, never a
  semi-transparent background with no blur, which is the worst case for
  contrast.
- The computed contrast of any text over it tested against the LIGHTEST and
  the DARKEST backdrop that can appear behind it, not against one screenshot.

If a surface cannot meet that, it is solid. Solid is not a failure.

## 4. Palette

Kode Kinetics house brand, used by the proposal and both exports:

- Navy `#0B1F3A` — primary
- Gold `#C8963F` — accent

Product palette:

- Navy `#0B1F3A` — primary, nav, headers
- Cobalt — interactive: links, focus rings, selected rows, primary buttons
- Gold `#C8963F` — the accent that appears in anything the City sees beside
  the proposal: cover, section marks, the one emphasis colour in a screenshot
- White and neutrals — surfaces, borders, table rules

Why gold stays: Waseem's screens are printed inside a navy-and-gold document.
A navy-and-cobalt UI in a navy-and-gold proposal reads as two brands to an
evaluator. Cobalt does the functional work, gold does the brand work.

Cobalt must be chosen to clear 4.5:1 on white for text and 3:1 for focus
rings and non-text indicators (1.4.11). Pick the value from the contrast
requirement, not from a screenshot.

### 4.1 A tenant's own colour (amended 27 Nov, supervisor decision 5)

A City seeing its own colour in the product is a selling point, so a tenant's
brand colour stays. It is allowed to replace exactly two tokens, and only when
it passes the same contrast the default passes. Otherwise the default stays.

| Tenant setting | Replaces | Kept only if |
| --- | --- | --- |
| `primary` | `accent` (cobalt): links, focus rings, selected rows, primary buttons | 4.5:1 as text on `surface` and on `base`, and `accent-contrast` (white) reads 4.5:1 on it |
| `ink` | `ink` (navy): body text, headings, the header | 4.5:1 on `surface`, `base` and `error-surface` |

That is what `BrandPalette.From` in `Web/DesignTokens.cs` does today. This
section describes the code, and the code is the control. A tenant colour that
fails is dropped silently and the page renders in cobalt and navy; it is never
lightened, darkened or "fixed".

Gold, error, the neutrals and the borders are never replaced by a tenant
setting. A tenant cannot make the product fail AA by saving a pale colour, and
a screenshot taken for the proposal shows the default palette unless it is
deliberately taken on a branded tenant.

## 5. Two of these are backend scope, not styling

Do not let either be smuggled in as frontend work.

- **Saved filters** are per-user state. They need a table, a migration, RLS
  policies scoped to the owning user within the tenant, and mutation-gate
  coverage like anything else. Not in the six flows. Raise a contract request
  before any of it is built.
- **Interactive dashboards with business metrics** are on the charter's cut
  list. § 6 of the proposal scopes the dashboard to registrations by status.
  Build that and nothing more. Anything further is post-v1 and goes in
  `docs/NOTES.md` as named, dated scope, not into a sprint.

## 6. Accessibility testing means two things, and we owe both

The axe gate in the W6 harness is proven to block, and it is not enough. Axe
catches roughly a third of WCAG failures. Everything that matters most to a
business owner on a phone — focus order, announcement of errors, whether the
form is usable without a mouse, whether a status change is announced — axe
cannot see.

So:

- Automated: axe on every public surface, blocking, in CI.
- Manual: a keyboard-only pass and a screen-reader pass on each of the six
  flows, by a person, recorded. `docs/PILOT-READINESS.md` gap 16 already names
  this as needing a person and it is not yet assigned. It must be assigned,
  with hours, before § 10's conformance report can be issued.

An error summary that works without JavaScript, and a correct page title, are
already W2.1 round-1 findings. They are not nice-to-haves; they are 2.4.2 and
3.3.1, and they were caught because a reviewer looked. Keep looking.

## 7. Shell

One shell, every authenticated surface:

- Left nav, collapsible, keyboard reachable, current item programmatically
  determinable (not colour alone).
- Top command bar: tenant/City mark, global search, account.
- KPI strip where the page has numbers worth showing, and omitted where it
  does not. An empty KPI strip is worse than none.
- Main canvas.
- Right contextual drawer for detail, never a page navigation for a detail
  view the user will close.

Split-view is the staff queue's canvas: list on the left, the selected
application on the right, keyboard navigable between rows without losing the
detail pane.

## 8. States are not optional

Every data surface ships four states before it is reviewable: loading, empty,
error, and populated. An empty state names what goes there and how to put it
there. An error state says what failed and what to do, never a status code.

A surface submitted without all four is returned without review.
