# Run the build

Single entry point. Everything needed to take Portico from here to the
December 8 demo without further input from outside this repo.

## Where things stand, 26 Nov 16:00 ET

| | |
| --- | --- |
| Database layer | Green. 49/49 across four suites. Six migrations, all idempotent |
| W0 app skeleton | Branch `w0-app-skeleton`. 20/39, two known causes, both fixable |
| W6 harness | 79 pass, 4 red. Three from a regex coupling, one missing matrix row |
| W1 to W5 | Not started. Blocked on Gate A |
| Gate A | FAIL |

## Read these, in order

1. `docs/SUPERVISOR-DIRECTIVE.md` - decisions, sequence, fan-out, standing orders
2. `docs/GATE-A-REVIEW.md` - the current failures with file and line
3. `.claude/agents/supervisor.md` - how to supervise
4. `.claude/agents/supervisor-loop.md` - the cycle to run on a cadence

## Do this now

**1. Commit.** `.claude/` and `bin/` were silently gitignored and are now
tracked. Commit them, plus 006, the step-3 test changes, and the harness.
Nothing dispatches until the orchestration layer is in git.

**2. Close Gate A.** Three bounded tasks. Dispatch each to a fresh agent in
its own worktree rather than resuming a stale session.

- *W0 fix.* Wire `StaffAuthEndpoints.cs` to `resolve_staff_login` (lines 78,
  143, 181) and to `record_auth_event` from 006 for the auth.* events. Three
  call sites and one function. Target 39/39.
- *W6 fix.* `tests/lib/schema-constraints.ts` parses DDL with a regex and
  broke when 001 gained `if not exists`. Query `information_schema.tables`
  against a migrated database instead, so it tests the schema rather than the
  text of the file producing it. Add the missing matrix row for
  `GET /api/staff/businesses`.
- *Hardening suite.* It only passes on a seeded database. Make it seed its own
  fixture, and add it plus the security suite to `setup.sh` and CI, which
  still run only the isolation suite.

**3. Then W1 alone.** Not in parallel. W3 cannot be tested without a real
business login. 006 gives W1 everything it was missing: `app_session`,
`auth_token`, `login_attempt`, `claim_business()`, and the three resolvers.

**4. Then W2, then W4, then W3, then W5 export only.** Three at a time, never
six. Segments, outreach, dashboard, branding and form publish are cut.

## The one rule that keeps biting

**Session context always enters from outside the application role.** Anything
the app looks up about itself under row-level security is a bootstrap
deadlock. It has caught us five times: `resolve_tenant`, the security test,
the isolation test, staff login, and pre-auth audit. Each time the fix was a
narrow security-definer resolver, never a wider policy. W1 will hit it again
on session establishment.

## Never merged on trust

Tenant isolation. Authorization enforcement. Server-side validation. Audit
completeness. Accessibility.

When the date is at risk, cut from the cut list and announce it. Never
silently drop scope, never quietly move a date.

## What counts on Dec 8

Six flows, nothing else. Submit a registration with an attachment; claim a
record and update it; staff review with MFA and an audit row; the second form
type with no form-specific code; a full export; the public form under a
screen reader.
