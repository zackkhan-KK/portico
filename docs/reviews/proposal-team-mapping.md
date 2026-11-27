# Proposal team table mapped to the build (27 Nov)

The owner supplied the proposal's team-assignment table. It is the first
proposal content available to the build; the document itself is still absent
(PILOT-READINESS gap 14), so this maps the table alone.

| # | Proposal team and assignment | In the build | State |
| --- | --- | --- | --- |
| 1 | SME CTO — integration, supervision, acceptance | `supervisor` | Exact. Owns main, the gates, dispatch, acceptance |
| 2 | Senior UI/UX — shared design system and application shell | W9 (`design-lead`, `ux-designer`, `ui-designer`, `frontend-architect`) | Exact as of 27 Nov. `frontend-architect` owns `Pages/Shared/**`, `portico.css` and `design/portico-tokens.json`, which is the design system and shell |
| 3 | Full-stack 1 — public registration portal | W2 | Built. W2.1 merged; flows 1 and 4 surface on main |
| 4 | Full-stack 2 — business self-service portal | W3 | In rework. W3.2 round 1, 11 blockers |
| 5 | Full-stack 3 — city staff console and business directory | W4 | Console merged. **Business directory exists only as API** (`GET /api/staff/businesses`, `/{id}`); no directory surface |
| 6 | Full-stack 4 — application review and workflow management | W4 | Built. Flows 3 and 4 pass end to end |
| 7 | Full-stack 5 — dynamic forms and program management | W2 data model | Dynamic forms **proven** by flow 4 (second form type, no form-specific code). **Program management is CUT** (`form publish`, cut list) |
| 8 | Full-stack 6 — reports, analytics and communications | — | **CUT ENTIRELY.** Dashboard, segments and outreach are all on the cut list. Only flow 5, a full export, survives |
| 9 | Backend and database — API integration and persistence | W1, W7, the db layer | Built. 11 migrations, RLS on every tenant table, mutation gate |
| 10 | Independent SDET — continuous Playwright and TDD validation | W6 harness + W8 `sdet` | Exact as of 27 Nov |
| 11 | Security and accessibility — permissions, isolation, WCAG | `sme-security`, `sme-database`, `sme-accessibility`, the mutation gate, `inspector-ux` | Stronger than sold. The gate proves a control load-bearing, which no proposal promised |
| 12 | DevOps — integration builds and deployment | W6 | Partial. CI exists but **refuses every job** (Actions billing, §1.4). Deployment decided, not built (gap 9); `w6/deploy-1` in round 1 |

Six map cleanly, four are partial, two are cut.

## Structural deviations, recorded not hidden

- The proposal separates teams 3 and 4. The build runs one W4 covering both the
  staff console and application review. A consolidation, not a gap.
- The build adds W7 (survivor backlog) and W8 (independent audit), which the
  proposal does not staff. Capability beyond what was sold.

## ESCALATION, charter §1.3

Two rows of the proposal staff work that the build has explicitly cut:

- **Team 6 entirely**: reports, analytics and communications. The cut list in
  `SUPERVISOR-DIRECTIVE.md` §"Revised fan-out" reads "Segments, outreach,
  dashboard, branding, form publish — **Cut.** Not in the six flows." NOTES §6
  carries the deferral with its date and its six surviving mutants.
- **Team 5's "program management"**: `form publish` is on the same cut line.

§1.3 says the proposal is the commitment and the build serves it, and that a
contradiction is an escalation rather than a rework. This is that contradiction,
and it has been unverifiable since 26 Nov because the document is not in the
repository.

**It turns on a distinction only the owner can make.** Either:

(a) the proposal **commits deliverables** for teams 5 and 6 against a date. Then
the cut list breaches what was sold, and the plan needs re-cutting: scope
renegotiated with the buyer, or more time. Eleven days out, that is an owner
decision and a material one.

(b) the team table describes **staffing and capability** for a longer
engagement, with 8 Dec as a demo milestone. Then the cut list is sound, the six
flows are the right target, and this mapping is simply the record.

Nothing in the build should change until that is answered. Do not start work on
reports, analytics, communications or form publish on the strength of this table
alone: §2 cuts them, and a workstream dispatched against a misread table eleven
days from the target is the most expensive mistake available right now.

Closing gap 14, the proposal and `BUILD-CONTRACT.md` into `docs/`, resolves this
and every future instance of it.
