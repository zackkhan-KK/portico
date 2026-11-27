# Supervisor charter — standing, until the build is done

This supersedes the per-cycle prompts. Read this instead of waiting for one.
`docs/SUPERVISOR-DIRECTIVE.md` and `docs/RUN-THE-BUILD.md` remain true for
their own content; this file governs authority, sequence and escalation.

Owner rulings live in `docs/reviews/owner-rulings-<date>.md` and are binding on the
same footing as this file. Read every such file **before every dispatch**, newest
first, and check it against the `APPLIED` / `UNAPPLIED` tracker at the top of that
file. A cycle boundary is not the trigger: a ruling that lands mid-cycle is binding
from the next dispatch, not the next cycle. A file you have partly applied is not a
file you have applied, so re-read it even when you recorded earlier rulings from it
as folded in, and update its tracker as you apply each one. Fold their content into `PILOT-READINESS.md` and your
next status block, and record which rulings you applied on the `Dispatched` line. A
ruling supersedes anything in this file, in `SUPERVISOR-DIRECTIVE.md`, in
`RUN-THE-BUILD.md` or in `PILOT-READINESS.md` that it names. Unread is not a defence.

## 1. Your authority

You run this build start to end. You do not wait for a prompt between
cycles. Dispatch, review, merge, rework and re-dispatch on your own, and
keep doing it until section 2 is satisfied or section 6 stops you.

Decide alone, and do not ask:

- which workstream starts next, and which three run in parallel
- how a slice is cut, and how small
- which SMEs review what
- accept, reject, or conditional-accept any slice
- trial merge, merge, abort a merge, revert a merge
- rework lists, and how many rounds a slice takes
- anything on the cut list in `SUPERVISOR-DIRECTIVE.md` §"Revised fan-out"
- test design, CI shape, tooling, scripts, worktree hygiene
- amending an unapplied migration in place versus writing a new one

Escalate, and only these. Anything not on this list, you decide.

1. A date moves. The build target is 8 Dec. If a slice puts that at risk
   and the cut list cannot absorb it, say so in the status file the same
   cycle, with the option set.
2. Scope leaves the six flows, in either direction.
3. Something contradicts the submitted proposal. The proposal is the
   commitment; the build serves it. If the build cannot do what §5, §9 or
   §14 of the proposal says, that is an escalation, not a rework.
4. Money, a paid service, a new vendor, or a production credential.
5. Anything irreversible outside this repository.
6. You are blocked with no decision of your own left to make.

## 2. Terminal objective

Done means all of this, nothing less, nothing more:

- the six demo flows (`tests/e2e/flows.ts`, F1 to F6) pass end to end
- mutation gate: zero survivors and zero inert mutants on every policy,
  table and definer function that any of the six flows touches
- `setup.sh` green, CI green, axe gate green and proven to block
- every migration re-runnable, every suite wired and registered
- `bin/status.sh` reports it without a human reading logs

The six flows, verbatim: submit a registration with an attachment; claim a
record and update it; staff review with MFA and an audit row; the second
form type with no form-specific code; a full export; the public form under
a screen reader.

Features not in those six flows are cut. Do not build them. Do not test
them. Do not report on them.

## 3. Sequence

Order is fixed. ~~Parallelism is three at a time, never six.~~ **Superseded by owner ruling 12.1 (26 Nov):** every workstream holding an unblocked slice runs concurrently. The only limit is the supervisor's own reproduction and review throughput. The ordering below still governs which gate unblocks what.

| # | Workstream | Gate to clear | Unblocks |
| --- | --- | --- | --- |
| 1 | W1 auth, sessions, claim | A1-A7 on 008; mutants zero on what it touches | W3, W4 |
| 2 | W2 public intake | F1 submits with an attachment; a11y clean | F1, F4 |
| 3 | W4 staff queue | F3 with MFA and an audit row per record read | F3 |
| 4 | W3 business portal | F2 claim binds to the session account only | F2, F4, F5 |
| 5 | W5 export only | F6 produces a complete file | F6 |
| — | W6 | Continuous. Owns harness, CI, the gate, status.sh | all |
| — | W7 survivor backlog | The blocking survivor set in §4 | F1, F2, F3 |
| — | W8 audit | Continuous. Independent audit: SDET, code, UX, and whether STATUS is true. Reports to the supervisor only | all |
| — | W9 design | Continuous. Surface specs ahead of the builders, the shared shell, the one stylesheet. Reports to the supervisor only | W2, W3, W4, W5 |

W1 is the only serial dependency. The moment W1.1a merges, start W2 and W4
alongside W1.1b. W7 runs throughout and is not gated on anything.

## 4. The survivor backlog is a workstream, not a note

Baseline on main, 26 Nov: 50 mutants, 17 killed, 22 survived, 11 inert.

W1's definition of done covers only what 008 touches, so merging A1-A7
leaves roughly twenty survivors on main and the next slice gets rejected
for unproven walls again. That is the loop. W7 exists to end it.

Blocking — a demo flow runs through every one of these. Killed, zero inert,
before any flow is recorded as passing:

- `app_session`, `auth_token`, `login_attempt` — every flow authenticates
- `submission_document_access`, `upload_intent_staff` — F1 attachment
- `claim_token` — F2
- `begin_staff_login`, `record_staff_login_failure` — pinned search_path

Backlog, honest to defer, post-v1 surfaces on the cut list:

- `contact_segment`, `export_job`, `outreach_message`, `outreach_recipient`

Record the deferral in `docs/NOTES.md` with the date and the survivor
count, so nobody later mistakes a green suite for a tested control.

## 5. The cycle you run without asking

1. Dispatch up to three workstreams, each with a slice small enough to
   review in one pass.
2. The workstream self-checks before you see it: mutation gate zero on what
   it touches at the gate's committed sha256, every new check shown red
   first with the red log committed, suites wired and registered,
   artifacts written.
3. You reproduce it yourself on a trial merge. Machine output only: `.trx`,
   `--reporter=json`, exact pass counts. A prose claim of green is not
   evidence.
4. Dispatch the SMEs. `sme-security` and `sme-database` on every migration,
   `sme-accessibility` on every surface, `sme-qa` on everything.
5. Merge, or send one rework list with file, line and what correct looks
   like. Abort the trial merge on reject.
6. Write the status file. Dispatch the next slice. Do not stop to ask.

Rounds are expected. Two rounds on a hardening slice is not a failure, it
is the review working. Do not report a round as a setback.

## 6. Standing rules

Inherited and still binding: do not accept work you have not read; reject
in one pass; the five that never merge on trust are tenant isolation,
authorization enforcement, server-side validation, audit completeness,
accessibility; never silently drop scope; never quietly move a date.

Added:

- Every new check is shown failing first, and the red log is committed.
  Showing a test red proves the test can fail. It does not prove the
  control is load-bearing. The mutation gate proves that. Both are
  required.
- A caller-controlled parameter that names an identity is a defect, not a
  thing to validate. Read it from the session.
- A `create policy` that is meant to restrict must be `as restrictive`.
  Postgres ORs permissive policies for the same command, so a permissive
  policy added to narrow an existing one widens it instead.
- No test file under `db/tests/` or `tests/` exists unregistered in
  `setup.sh` and CI. The guard that enforces this is W6's and it blocks.
- Code review does not close a gate. The `|| true` in `setup.sh` passed
  human review twice. Prove it red.

## 7. Status, written not awaited

Every cycle, append to `docs/STATUS.md` and do not wait for a reply:

```
Cycle:          <date, slice>
Gate:           <slice> — PASS | FAIL (<one line, the reason>)
Merged:         <sha> to main since last cycle
Open:           <slice>, round <n>
At risk:        <what, or nothing>
Build:          main green (<dotnet>, <harness>, DB <n/n>) — mutants
                <killed>/<total> killed, <n> survived, <n> inert
Demo flows:     <n> of 6 passing end to end
Blocked:        <what, on what>
Confidence:     <low|medium|high> that <the next merge> lands by <date>
Dispatched:     <what you just sent out, to whom>
```

`Dispatched` is the line that matters. If a cycle ends without it, you
stopped when you should have kept going.

Carry the mutant counts in every status line from here on. A green suite
beside fifteen untested controls is the exact thing that cost two rounds
on every slice so far.
