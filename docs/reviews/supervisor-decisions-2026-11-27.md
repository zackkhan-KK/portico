# Supervisor decisions under the owner's delegation (27 Nov)

The owner, 27 Nov: "don't wait on me, take decisions autonomously, you have all the details."

These are decided and dispatched. Each is reversible, and the owner can overrule any of them. Where a choice would have meant accepting a security risk on the owner's behalf, the supervisor chose a course that removes the need to accept it.

| # | Item | Decision | Who acts |
| --- | --- | --- | --- |
| 1 | Registration-letter scope | **No letter in the demo or v1.** The accepted status is "Certified" (W2.5 relabels the seed and the pinned f4 expectations). A letter is post-v1. | W2 (W2.5) |
| 2 | Encrypted PDFs (gap 21f) | **Refuse them, failing closed** (the current behaviour), with a plain message to the applicant: "This PDF is password-protected. Upload a copy without a password." | W2 (W2.5) |
| 3 | Upload starvation (gap 18) | **Fix, do not accept.** A per-IP-per-minute upload rate limit is added to W1.1e.2, alongside the concurrency cap. The demo is not publicly exposed in the meantime. | W1 (W1.1e.2) |
| 4 | Gap 17 (RLS trusts identity settings the app role can set) | **Not accepted. Operating rule:** the demo and every pre-pilot environment hold synthetic data only. Real client data needs either the owner's written acceptance or the post-demo signed-session-context work. | Owner, before any real data |
| 5 | Tenant colour against cobalt (DESIGN-DIRECTION §4) | **The tenant colour stays for the demo**: a customer seeing its own brand is a selling point, and changing the stylesheet that flows 3 and 4 render through is a regression risk (ruling 14.6). W9 amends §4: a tenant's primary replaces cobalt for interactive elements only when it passes AA contrast against its backgrounds; otherwise cobalt. | W9 |
| 6 | Export scope against the openapi "Data Portability Commitment" | **The v1 build scope is one full CSV export** (`businesses.csv` and `submissions.csv`). The openapi is narrowed to what is built, so the spec never promises unbuilt formats (integration step 6). Whether this meets the contractual wording is a check against the proposal, which only the owner holds. It is recorded in PILOT-READINESS. | W1 / W5.2 at step 6; owner for the contract check |
| 7 | Code-owner review on main | **Not enabled before 8 Dec.** Required code-owner review would block the supervisor's integration merges during the run-in. Revisit after the demo. | — |

## Decided later the same day: questions from W9's specs (merged as 0574978)

| # | Item | Decision | Who acts |
| --- | --- | --- | --- |
| 8 | Export packaging | **One ZIP** (`application/zip`) holding `businesses.csv` and `submissions.csv`, each UTF-8 with a BOM. The download is one link. The f6 e2e changes to unzip and assert both files. | W5.2 |
| 9 | Row count | `row_count` stays the total. The page shows "N records". Per-file counts go in a `manifest.csv` inside the ZIP. | W5.2 |
| 10 | Timestamps in the export | ISO 8601 in UTC, with "UTC" written in the header names and on the page. | W5.2 |
| 11 | Export column list | One constant in code, read by both the worker and a test. The page describes the files from it. | W5.2 |
| 12 | Business-owner forgotten password | **Out of scope for the demo.** The contact line says to contact the tenant. Recorded as a pilot gap (PILOT-READINESS gap 25). | — |
| 13 | `portico.css` ownership against W3.2 | W3.2 item 19 (promote `.card`, `.card--narrow` and `dl.facts`) was dispatched before ruling 14. W4 finishes it in W3.2, and that hunk is reviewed by W9's frontend-architect at merge. From now on, all `portico.css` and `Pages/Shared/**` changes are W9's. `business.css` is folded in by W9 after W3.2 merges. | W4 now; W9 after |
| 14 | DESIGN-DIRECTION §4 amendment | The classifier refused W9's edit. The supervisor does not make it for W9. The tenant green measures 7.06-7.94:1 on every surface, so **no change is needed for the demo**. W9's draft text is in its report, for the owner. | Owner, optional |

Still the owner's, because each needs an action or an artefact the supervisor cannot supply:
- **The W1.1b merge.** `git -C /private/tmp/w1.1b-run3 merge main`. The permission classifier refused it to the supervisor as "undermining oversight"; it was already refused to W1.
- **W1's blocked checkout.** Five protected `.claude/agents` files block the switch to w5.1. To unblock:
  `git -C /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a4cb4570d05d845f7 checkout -- .claude/agents`
  `git -C /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a4cb4570d05d845f7 checkout w5.1`
- **W9's checkout**, with the same protected-files issue:
  `git -C /Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-adc1f5c030ca35c7e checkout -- .claude/agents`
- **GitHub Actions billing** (payment).
- **The proposal file** into the repo.
