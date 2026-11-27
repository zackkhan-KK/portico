From:    W9
To:      Supervisor
Status:  OPEN
Blocks:  nothing. No W3.2 round-2 item waits on any of this (ruling 14.8).
Asked:   27 Nov

# W9 cycle 1 report

Branch `w9/specs-2`. Baseline read: `w3.2` (src identical from e725734 to f734b1f; round 2 has since moved on), `w5.2`
for the export API and 012, `main` d3b07f0 for the stylesheet.

## Specs ready for dispatch

| Spec | Flow | What it is for |
| --- | --- | --- |
| `docs/design/surface-flow2-journey.md` | 2 | The IA spine: 13 steps, each with its named entry point and exit, and a checklist mapping each step to an e2e assertion through links, not `goto`. The reference W3.2 items 4 and 7 are checked against. |
| `docs/design/surface-claim-invite.md` | 2 | Staff business page and every `/account/claim` state. |
| `docs/design/surface-business-portal.md` | 2 | Sign-in, account, record, applications. Answers W8 ux 9 and 10; status words per stored status. |
| `docs/design/surface-export.md` | 5 | The whole job lifecycle once W5.2's worker is real; answers W8 ux 8. One choice OPEN (one ZIP or two downloads), asked of W5. |
| `docs/design/inventory-observed.md` | all | The component inventory as it exists on w3.2, with duplicates ranked. Input for frontend-architect. |

Every item in them is marked BUILT (with file:line, the conformance reference), DELTA (not built, with the open item it
answers) or GAP (owned by no list). Deltas name no workstream; you dispatch.

Also on the branch: `DESIGN-DIRECTION.md` §4.1, the tenant-colour amendment you asked for in decision 5. It describes
`BrandPalette.From` as built; no code changed.

## Findings, ranked by what a buyer sees on 8 Dec (10, the cap)

1. **Every secondary button on main renders as a primary, including flow 3's decision buttons.** `portico.css:128-131`
   (`.button--secondary`, `--quiet`) loses to `.button` at `:214-227`: same specificity, later wins. Accept and the other
   decisions look identical (`staff.js:1030`). Second defect, same block: `.button:hover` beats
   `.button[aria-disabled]`, so a busy "Saving…" under the pointer is muted on navy, 2.15:1. **Recommend** a
   frontend-architect slice, R1: move the variant and disabled rules below `.button:hover`. It visibly changes flow 3, so it is
   your call under 14.6: full served e2e green, `sme-accessibility`, and before/after screenshots. Verified by me in the
   sheet; rendered by ui-designer.
2. **Flow 2's own scenario has no way in (GAP G1).** F2 is "a *migrated* business claims its record" (`flows.ts:26`). The
   only link to `/staff/businesses/{id}` is an application's "Business record". A migrated record has no application, and
   the e2e passes only because its fixture has one. `GET /api/staff/businesses` exists with no page. **Decide:** a
   "Businesses" rail item and list page (spec in the journey file, no backend), or the demo uses a record that has an
   application.
3. **The export list has no styles.** The flow 5 screen shows bullets and one run-on line (`staff-exports.js:79-96`; no sheet
   styles `ul.exports`). R8 (`staff.css`) plus V-D2 (row markup).
4. **Failed exports count against the 3-per-24h cap** (w5.2 `012_export.sql`, the `v_made` count has no status filter).
   Three worker failures in rehearsal lock the administrator out for a day. Asked of W5 in
   `w9-to-w5-export-download-shape.md`; it changes W5's contract, so it is yours to rule.
5. **"More information needed" and "declined" are dead ends for the applicant, and the fix is unblocked.** W8 ux 3 was
   deferred for W2.5's contact setting. That setting already exists and is seeded (`TenantView.SupportEmail/Phone`,
   `001_lakeforest.sql:8`). It is never drawn on a signed-in page, because the footer is public-chrome only. D3: one contact
   line under those rows. W4.3 need not wait for W2.5.
6. **Staff cannot get back from the business page except by browser Back, and the rail marks nothing current there.**
   D1 (`?from=` back link) and D2 (rail current item). D2 needs `Web/ShellModel.cs`, which is outside W9's write line:
   whoever owns it, or G1's rail item, fixes it.
7. **A server fault on any page route shows raw API JSON (GAP G2).** `Program.cs` `UseExceptionHandler` answers every route
   as an API. The HTML error state belongs in the shell, and W9 can build the partial. The routing change is in
   `Program.cs`, so W9 needs its owner to route page paths to it.
8. **Claim dead ends and untrue sentences** (claim-invite D4, D5): no notice after a successful claim; "Confirm your email
   address first" with no such step (`BusinessAuthEndpoints.cs:337`); "Your account was not created" on a signed-in
   failure.
9. **Nobody can reset a claimed owner's password (G4).** There is no reset endpoint. The spec's forgotten-password words say
   "contact {Tenant}" and promise nothing (D8), but staff can only invite unclaimed businesses. **Decide** the demo answer if
   a buyer asks.
10. **`BrandPalette` never checks gold against a tenant's `ink`.** The lightest ink it accepts gives the header rule and
    skip-link ring 1.92:1 against 3:1. The demo tenant is unaffected (6.21:1). Post-demo, `Web/DesignTokens.cs` owner.

## Not this cycle

- **frontend-architect:** not dispatched. R1 is the only shell change worth its risk before 8 Dec, and it touches flow 3. R2
  to R8 are additive or portal-only and can ride behind it if you dispatch it.
- **Conformance of built surfaces to these specs:** not reviewed. They were not merged and W3.2 round 2 is in flight;
  `inspector-ux` and I do not both take the same surface in one cycle (15.5).
- **The `staff.css` fold:** deferred past 8 Dec (14.6), untouched.

## Dispatch, rejection and arbitration asked of you

Rule on 1, 2, 4 and 9. Dispatch the deltas you accept to the owning workstreams.
