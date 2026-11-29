# Run the build

Single entry point. Everything needed to take Portico from here to the
December 8 demo without further input from outside this repo.

## Where things stand, 26 Nov (after Gate A)

Every number below has committed evidence under `artifacts/`.

| | |
| --- | --- |
| Gate A | **PASS**, run 6 (`artifacts/gate-a/run-6/MANIFEST.md`) |
| Database layer | 70/70 across five suites (10/20/12/7/21). Seven migrations, idempotent on a second run |
| W0 app skeleton | Merged to `main`. `dotnet test` 52/52 |
| W6 harness | 88 pass, 1 skip (colour tokens, waiting on the design file) |
| W1 | Started. Slice W1.1a, migration 008: `portico_definer` owner role, `search_path` retrofit on 002-007 |
| W2 to W5 | Not started. Wait on W1 |

## Definition of done (from 26 Nov, user directive)

No slice goes to SME review until all three of these hold:

1. `db/tests/mutation_gate.sh` exits 0 for every policy and security-definer function the slice
   touches (`--only-policy` / `--only-function`), with its artifacts committed under
   `artifacts/mutation/<run>/`. A survivor is an untested control, and zero survivors is the only
   acceptable count.
2. Every new check has been shown red first, with the red log committed.
3. The slice's own suite is wired into `setup.sh`, CI and `bin/status.sh`. The registration guard
   enforces this.

The SMEs then review what the gate cannot see: semantics, the API contract, error taxonomy and
accessibility. They do not spend a round asking whether a wall is load-bearing. The gate decides that.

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

## The export store: backup and restore

The export store (`Export:StoragePath`) holds `exports/.portico-exports-root`, a
marker the store writes when it creates `exports/`. **Keep it in every backup
and restore it with the directory.** The retention sweep deletes expired export
files only while it can see that marker; without it (an unmounted volume, an
empty volume mounted over `exports/`, a restore that lost it) it refuses, logs
the refusal at **Warning** ("... REFUSED ...") and marks nothing, instead of
reading the empty directory as "no files" and recording every expired export as
purged.

### Upgrading an existing export volume (one time)

A volume that already held `exports/` before the store began writing the marker
has none, so the sweep refuses it for good, and the Warning above is the only
sign. Once, as the service user, after checking that the storage root is the
real volume (mounted, and holding the exports you expect):

    bin/write-export-root-marker.sh <the value of Export:StoragePath>

It writes the marker with mode 0600, exactly as the store does. It never creates
`exports/`, never follows a link, and never overwrites a marker that is there
(exit 0 "already present"; exit 2 when `exports/` is missing or a link). The
same step covers a volume mounted at `exports/` itself that the store did not
create, and a restore that lost the marker.

### How long a stale temp file can stay

A killed export attempt leaves `<job>.<attempt>.zip.part`. The sweep looks inside
a tenant's directory only in a pass in which that tenant has a purge candidate,
so a stale temp file waits for its tenant's next candidate: at the latest one
hour (the download window) after that tenant's last job finished or failed, plus
the 15 minute grace for a job that failed with its attempts used up. It is not
swept on its own, on purpose: listing the directory of every tenant that merely
has a running job would turn a pass over a few tenants into a pass over all of
them. If a tenant makes no export, nothing is written for it and there is nothing
to sweep.
