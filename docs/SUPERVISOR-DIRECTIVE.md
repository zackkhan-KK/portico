# Supervisor directive — 26 Nov, 15:15 ET

You are the supervisor. Read `.claude/agents/supervisor.md`, then this. This
supersedes any earlier instruction to the six workstreams.

## Situation

Six windows ran. Two produced work. Four stopped without writing code.

**The four that stopped were right.** They each identified that the foundation
they were told to build on did not exist, and they refused to invent it. That
is exactly the behaviour the brief asked for and it saved a week of divergent
work. Say so to them. Do not treat a correct refusal as a failure to deliver.

| Window | State |
| --- | --- |
| W0 app skeleton | **Delivered.** Branch `w0-app-skeleton`, 39 tests passing, .NET 10, session middleware, staff auth with TOTP, audit-in-transaction, one real endpoint |
| W6 harness | **Delivered.** 76 tests, axe gate proven to block, role matrix driven from openapi.yaml, 8,000-record seed generator. Uncommitted |
| W1, W2, W3, W4, W5 | **Blocked.** No code written |

## What actually went wrong, and whose fault it was

Four things, none of them the agents'.

**1. `docs/BUILD-CONTRACT.md` was never exported into the repo.** Every single
window hit this. The README points at it and it does not exist. This is now
fixed: the contract ships in this package.

**2. The worktrees were created from the wrong repository.** `portico-w1`
through `portico-w6` are worktrees of `~/Downloads`, which is an OpsTrax
checkout at `d67cb1f`. They contain no Portico code. All six are useless and
must be destroyed and recreated.

**3. `portico-build` was untracked inside that same unrelated repository.** W0
fixed this on its own initiative and was right to.

**4. The delivered schema had four real defects.** These are mine, not the
agents'. All four are fixed and tested in migrations 003 and 004, shipped with
this directive:

| Defect | Found by | Impact |
| --- | --- | --- |
| "Staff-only" tables filtered by tenant but not by actor type | W0 | A signed-in business could read every staff password hash and TOTP secret, other businesses' account emails, and internal notes on other businesses' submissions. Not exploitable before a business session existed; W3 would have shipped it |
| `portico_app` held UPDATE and DELETE on `audit_event` | W0 | The application role could rewrite or erase the audit trail, voiding the audit integrity commitment in the proposal |
| No policy permitted an anonymous write | W2 | Public submission — the entire product — was impossible. Every insert by an anonymous actor failed |
| `submission_document.submission_id` NOT NULL, but uploads precede submission | W2 | No pending-upload model, no binding to uploader, no way for a cleanup job to find orphans |

There was a fifth, in `setup.sh`: it loaded the Lake Forest seed and the test
fixture into one database, both insert a `lakeforest` tenant, the fixture
insert failed, `othercity` was never created, assertion 2 failed, and `|| true`
swallowed it so the script exited 0. **A test harness that can report a false
pass is worse than no harness.** W0 and W6 found it independently. W0's fix is
correct; take it.

## Decisions — all of them, so nobody waits

| Question | Decision |
| --- | --- |
| Is there a build contract? | Yes. `docs/BUILD-CONTRACT.md`, shipped here. Authoritative |
| Make `portico-build` its own repo? | Yes. W0 already did. Keep it |
| Recreate the worktrees? | Yes. Destroy all six, recreate from the Portico repo |
| Who owns W0's app layer? | **W0 is Integration Owner.** It owns `main`, migrations, shared middleware, the error shape, the audit writer and `openapi.yaml`. Nobody else writes a migration |
| Apply 003 and 004? | Yes, immediately, before any workstream restarts |
| Stack? | ASP.NET Core on .NET 10, as W0 built. Razor Pages server-rendered for public and staff surfaces, minimal JavaScript. W2's reasoning was right: it works on weak connections, server validation is the natural authority, accessibility is easier to get right. **W3, W4 and W5 use the same. This is not reopened** |
| Host-to-tenant mapping in dev and CI? | `lakeforest.localtest.me` — that domain and all its subdomains resolve to 127.0.0.1 publicly, so it works in Node, .NET and browsers without hosts-file edits. `*.localhost` does not resolve in Node, which is what the harness hit |
| The five auth events | `auth.login_succeeded`, `auth.login_failed`, `auth.password_reset`, `auth.mfa_enrolled`, `claim.consumed` |
| Where does the .NET test project live? | Move it out of `tests/`. `tests/` belongs to W6. Use `src/Portico.Api.Tests/` |
| Rate limits blocking CI from one IP | Exempt a configured CI address range in non-production environments only. Never in production |
| Who creates test accounts and resets fixtures? | W6 owns the fixture reset; W0 provides a seeding endpoint or CLI available only outside production |
| `GET /api/staff/businesses` missing from the spec | W0 adds it. Any endpoint absent from `openapi.yaml` fails W6's role matrix by design. That is the gate working |
| Migration 003 as proposal or approved? | Approved. Already written and tested. 20 assertions pass |

## Sequence — do these in order, do not parallelise them

**Step 1. One source of truth.** Confirm the Portico repo, commit the W0
baseline plus 003, 004 and the security tests, and merge `w0-app-skeleton`.
Destroy the six bad worktrees and recreate from the Portico repo.

**Step 2. Gate A.** On a clean database: all four migrations apply, the ten
isolation assertions pass, the twenty security assertions pass, W0's 39 tests
pass, W6's harness runs. Any failure here and nothing else starts.

**Step 3. Then, and only then, fan out.** Restart the workstreams. W1 first
and alone until its session and claim work merges, because W3 cannot be tested
without a real business login.

## Revised fan-out

Review capacity is the constraint, not agent count. Two US reviewers.

| Priority | Workstream | Why |
| --- | --- | --- |
| 1 | W1 auth and claim | W3 is untestable without it |
| 2 | W2 public intake | The demo rests on this surface |
| 3 | W4 staff queue | Demo flow 3 |
| 4 | W3 business portal | Demo flows 2, 4, 5 |
| 5 | W5 export only | Demo flow 6 |
| — | Segments, outreach, dashboard, branding, form publish | **Cut.** Not in the six flows |

Run three at a time, not six. Four reviewed beats six unreviewed.

## Things to carry forward from W0's report

Several are real and unowned. Assign them:

- Sessions cannot be revoked on password change, and a TOTP code is reusable
  within its window. `app_session` in 003 gives you revocation; a used-code
  table or a last-used counter closes the replay. **W1 owns both.**
- Staff MFA enrolment has no endpoint. **W1 owns it.**
- No login rate limiting. `login_attempt` in 003 gives you the window.
  **W1 owns it.**
- A `portico-pg` container is running on port 55440. Remove it.

## Standing orders

Do not accept work you have not read. Reject in one pass with file, line and
what correct looks like. Dispatch `sme-security` and `sme-database` on every
migration, `sme-accessibility` on every surface, `sme-qa` on everything.

The five that never merge on trust: tenant isolation, authorization
enforcement, server-side validation, audit completeness, accessibility.

When the date is at risk, cut from the cut list above and announce it. Never
silently drop scope, never quietly move a date.

Report in numbers, with a decision attached to anything below high confidence.
