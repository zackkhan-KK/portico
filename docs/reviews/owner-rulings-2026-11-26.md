# Owner rulings, 26 Nov 2026

**APPLIED:** 1-10 (`fc106c2`). Rulings 4, 5, 9 landed in CI (gate aggregator, `tests/expected-skips.json`, the app job serving the app, action pins, push on main only). Ruling 6 live (`Pushed:` line). 11 and 12 look applied (W3 and W5 dispatched, cap lifted) — supervisor to confirm and set this line.
**Supervisor, 27 Nov, cycle 23. This line is set from W8's machine-checked audit, not from memory:**
- **11 and 12:**
  - Applied: 11(a) (four stale conditionals stamped), 11(d) and (e) (option sets and the cut-list statement in STATUS cycle 22), and 12.1 to 12.6.
  - Unverifiable: 11(b).
  - Partial: 11(c). It is applied to W1.1e (re-cut into W1.1e.1, now APPROVED) and to every slice from now on. W2.4, W5.1, W1.1b, W2.2 and W4.2 had already gone past round 2.
- **13: APPLIED.** W8 cycle 1 ran. Its 24 findings are triaged in `docs/reviews/W8-cycle1-triage.md` and corrected in STATUS cycle 22.
- **14: APPLIED.** W9 is dispatched on the 14.6 first task (branch `w9/specs-1`, specs only).
- **15 and 16: APPLIED at this dispatch.** Every active window (W1, W2, W4, W5.2, W6, W9) is told that reading is direct, that requests go through `docs/coordination/` and never block, and that approval, rejection, merging and dispatch stay with the supervisor. The supervisor reads `docs/coordination/` every cycle.

Issued by the technical lead on the owner's authority. These close four open
escalations and set one standing rule. Charter section references are to
`docs/SUPERVISOR-CHARTER.md`. Fold each into `PILOT-READINESS.md` and the next
`STATUS.md` block; do not wait for a prompt.

## 1. Hosting: self-managed Postgres 16 on a container host. Escalation 1.4 CLOSED.

`PILOT-READINESS.md` section "Decisions only the owner can make", item 1, option **(a)**.

One Linux VM running Docker Compose: the ASP.NET app, Postgres 16, and a mounted
volume for attachments. Migrations run as the real `postgres` superuser, which is
what migration 008 asserts on its first statement. Backups are ours to run.

Rejected, with reasons, so this is not reopened:

- **Neon, direct or through the Vercel marketplace.** Neon does not grant the
  Postgres superuser account; it grants `neon_superuser` instead, so 008's
  `rolsuper` guard stops the migration. The deeper objection is that roles created
  through Neon's Console, CLI or API inherit `neon_superuser`, which carries
  `BYPASSRLS`. 008 exists to stop a definer-function owner from bypassing
  `FORCE ROW LEVEL SECURITY`. On Neon the migration role bypasses RLS by
  construction, so the control 008 adds would be void even with the guard patched
  out. Routing through Vercel changes billing only, not the role model.
- **Vercel as the app host.** No first-party .NET runtime. The Docker-on-Functions
  path exists but Functions run a read-only filesystem with `/tmp` scratch only,
  which does not hold attachments, and serverless is the wrong shape for a Razor
  app with server-side sessions.
- **Option (c), the non-superuser redesign.** Not funded. It is 1 to 2 days of work
  plus re-review and it buys nothing that option (a) does not already give us.

Neon stays in use on other Kode Kinetics products. Migration 008 is the difference.

## 2. Attachment storage and scanning: ClamAV sidecar. Escalation 1.4 CLOSED. Gap 11 CLOSED.

ClamAV as a sidecar container in the same Compose file. `clamd` on a private
network, the app streams each upload with `INSTREAM` and records the verdict. No
vendor, no spend, no new production credential, and no client files leaving the
host. Storage is the mounted volume from ruling 1, for both the demo and the pilot.
No object storage.

This does not change W2.2's current slice. Keep writing `scan_status = 'pending'`
and keep the staff download gated on `'clean'`, which is the behaviour already
agreed. The audited `pending -> clean | infected | skipped` transition is the
definer function that 009's header reserves for W2.2; ClamAV is what calls it.
"Awaiting virus scan" on every file is correct until that lands.

## 3. Gap 16 owner: Waseem Khan. Escalation 1.2 CLOSED.

Named. Waseem owns the manual keyboard and screen-reader pass, roughly 18 h in two
sessions as estimated in `PILOT-READINESS.md`.

He needs a Windows machine for NVDA and JAWS. NVDA is free and JAWS runs in its
40-minute demo mode, which is long enough for a flow pass, so there is no spend and
this is not a 1.4 escalation. VoiceOver is on the Mac and iOS already.

Session 1 covers flows 1, 3, 4 and 6 once W2.1 and W4.2 merge. Session 2 covers
flows 2 and 5 after W3 and W5. Proposal section 10's conformance report depends on
the recorded write-up, so the write-up is a deliverable, not a note.

## 4. CI and branch protection: signal first, gating second.

Order, and it matters:

1. Enable Actions on `kodekinetics79/Portico`.
2. Push `main`. See ruling 5.
3. Let the first run happen and fix what it surfaces. CI has never executed in this
   repository, so every green result to date is local. Expect first-run wiring
   failures and treat them as such, not as product defects.
4. Add the aggregator job below, because required status checks are per job.
   `portico-tests` is the workflow name and cannot be required.
5. Protect `main` with a ruleset requiring the single `gate` check, with the owner
   account as a bypass actor. CI then reports on every push and blocks nobody.
   Required checks otherwise reject direct pushes to `main`, which would stop the
   supervisor merging and halt the build.
6. Remove the bypass at the 8 Dec freeze.

```yaml
  gate:
    name: gate
    if: always()
    needs: [harness, dotnet, postgres16, app]
    runs-on: ubuntu-latest
    steps:
      - name: Every required job succeeded
        run: |
          results='${{ join(needs.*.result, " ") }}'
          echo "needs: $results"
          for r in $results; do
            [ "$r" = "success" ] || { echo "::error::a required job reported $r"; exit 1; }
          done
```

`if: always()` with an explicit result check is deliberate. Without it a skipped or
cancelled dependency leaves the gate skipped, and a skipped required check is
reported as neutral rather than failing.

Also fix while in that file: `on: push` with no branch filter plus `on:
pull_request` runs every PR branch twice. Restrict `push` to `main` and tags.

## 5. Replace the surface skip clause. Do not delete it yet.

`vars.PORTICO_WEB_SERVER_CMD != ''` on line 167 of the workflow stays until the
ledger below exists. Deleting it today sets `PORTICO_STRICT_SURFACES=1` on `main`
with zero Razor pages, every missing surface throws instead of skipping, and `main`
goes red and stays red until W2.1 and W4.2 land. Combined with ruling 4 step 5 that
would block every merge.

The clause is still the defect it looks like. A repository variable nobody set is
quietly turning 186 skipped specs into a green job, which is the same shape as the
`|| true` in `setup.sh` that passed human review twice (section 6). Replace it, do
not merely delete it:

- Commit an expected-skip ledger listing every spec allowed to skip and the
  workstream it waits on. `scripts/waiting-report.ts` already derives this from
  `FLOWS` and `SURFACES`, so the ledger is a committed snapshot of that, not new
  machinery.
- CI asserts the skipped set equals the ledger **exactly**. A spec that regresses
  into skipping fails. A spec that starts passing while still listed also fails, so
  the ledger is forced to shrink as each surface lands.
- When the ledger reaches empty, delete the variable clause and run strict
  everywhere.

W2's strict HTTPS run already supplies the seed ledger, and it should be used rather
than rebuilt: 9 accessibility sweeps of the sign-in and claim pages (W1, W3, W4),
1 staff accept and registration letter (W4), 1 `/api/public/uploads` now dropped
from the contract (W6 updates the flow file). That run is the model for every later
reproduction: own database, app over HTTPS, every skipped surface treated as a
failure.

## 6. Standing rule: push every cycle.

`main` is 49 commits ahead of `origin/main`, which is still at `d1269d3`. The
integration/c6 merge, both W7 export-job merges, every gate re-measurement and
cycles 8 and 9 exist on one laptop disk. That is the entire post-Docker recovery
with no second copy.

The Cowork sandbox blocks `git push`, so the supervisor pushes from its own terminal
at the end of every cycle. Add `Pushed:` to the section 7 status block. A cycle that
ends with `main` unpushed is not finished.

## 7. Still open, and still the owner's: the proposal is not in the repository.

Gap 14 and escalation 1.3. W2 has just dropped `/api/public/uploads` from the
contract, and nobody can check that against what was sold because the commitment is
not here. Contract changes are accumulating against a document the build cannot
read. Until `docs/` holds the proposal and `BUILD-CONTRACT.md`, section 1.3 is
unenforceable and every contract decision carries that risk. Keep recording them;
flag each one as unverified against the proposal.

---

## 8. Amendment to ruling 2: ClamAV is available locally, and 011 is missing the only thing that makes it usable.

The owner confirms ClamAV is installed on the build Mac. That is good for the demo,
but it exposes a gap in the current plan that matters more than the install.

**There is no database path for a scanner to report a verdict.** 009 line 141
revokes `update on submission_document from portico_app` outright, by design, so
that no staff user can flip `scan_status` from `infected` to `clean` unaudited.
009's own header defers the audited transition to W2.2. The migration 011 contract,
written 27 Nov, does not contain it: its scope is idempotency binding,
`form_version`, upload metadata, `was_created` and the stale-intent sweep.

So as the plan stands, W2.2 cannot deliver scanning at all. Every attachment stays
`pending` permanently, by construction, and flow 3's staff download path can never
be exercised because nothing can ever reach `clean`. "Awaiting virus scan" is not a
placeholder in this state, it is the only reachable outcome.

### 8.1 Add item 6 to the 011 contract

A definer function, in 011 rather than a new 012, because W2 already owns 011 and
attachment concerns belong together:

- `set_document_scan_status(p_document_id uuid, p_status text, p_detail text default null)`.
- Enforces `pending -> clean | infected | skipped` only. No transition out of a
  terminal state, no `clean -> clean` re-assertion, no backward move. A rejected
  transition raises.
- Writes an audit row on every call, including rejected transitions.
- Owned by `portico_definer`, `search_path = pg_catalog, public, pg_temp` pinned,
  EXECUTE to `portico_app` only with `revoke ... from public`, per 008's rules which
  011's contract already states.
- Added to `db/tests/definer_008_test.sql` S1 (expected function list) and S5
  (privilege matrix). 008's header requires this of every later definer function and
  the suite fails until it is done.
- Mutation gate zero survived and zero inert on it, as 011's rules already require.

### 8.2 One scanner client, transport-configurable

Do not write a local path and a container path. The client takes a clamd endpoint
from configuration, TCP `host:port` by default with a unix socket option, and
streams with `INSTREAM`. The same code then runs against local clamd on the build
Mac for the demo and against the Compose sidecar from ruling 2 for the pilot. The
sidecar is a deployment detail, not a second implementation.

Align the attachment size cap with clamd's `StreamMaxLength` and treat the
size-exceeded reply as a scan failure.

### 8.3 Fail closed, and test it red

This is the part that never merges on trust (charter section 6, authorization
enforcement). If clamd is unreachable, times out, returns a size-exceeded reply, or
returns anything that is not an explicit clean verdict, the document stays `pending`
and staff download stays blocked. Absence of a verdict is never a clean verdict.

Required tests, shown red first:

- clamd unreachable: status stays `pending`, download returns 403, audit row written.
- clamd returns `FOUND`: status becomes `infected`, download stays blocked.
- size-exceeded: status stays `pending`, download blocked.
- a second `set_document_scan_status` call on a terminal document raises.

### 8.4 If the schedule tightens

The cut is to ship with every document at `pending` and say so out loud in the demo.
The cut is never to default an unscanned document to `clean`, and never to gate
download on anything other than the database's own `scan_status`.

### 8.5 Local setup is not yet proven

Installed is not running. Homebrew's clamav ships sample configs only, has no
signature database until `freshclam` runs, and clamd will not start without one.
Before W2.2 depends on it, confirm `clamd` is running with a current database and an
endpoint the app can reach. This is config, not spend.

---

## 9. CI run 2 triaged. One job of four is vacuous, and it is the one that matters.

Evidence: `gh run view 45923693736`, run 2 on `70a9e91`.

| Job | Time | What it actually did |
| --- | --- | --- |
| Harness, contrast, axe gate, seed (PGlite) | 38s | **88 passed, 1 skipped.** Real work. Matches the local figure exactly. |
| API unit and integration tests (.NET, Testcontainers) | 1m7s | Ran. Test count not in the summary; see 9.3. |
| Migrations, synthetic seed and isolation on PostgreSQL 16 | 33s | Reported success with no suite output in the summary; see 9.3. |
| Demo flows (axe-gated) and role x endpoint matrix | 33s | **185 skipped, 0 executed, reported success.** |

### 9.1 Correction to the earlier reading

The 78-second total was not evidence of a fake run. Jobs run in parallel and the
longest was 1m7s, so wall-clock elapsed was never a measure of total work done. The
harness job's 88 passed in 13.8s is real and matches local. Three of the four jobs
appear to have done genuine work. The earlier claim that the whole run was vacuous
was wrong and is withdrawn.

### 9.2 What is genuinely broken

The `app` job. It skipped all 185 specs, executed nothing, and reported success.
That job carries the authz matrix and every one of the six demo flows. It is the
single job whose green would mean the product works, and its green means nothing.

Root cause is exactly line 167 as predicted: `vars.PORTICO_WEB_SERVER_CMD` is unset,
so `PORTICO_STRICT_SURFACES` resolves empty, so every missing surface skips rather
than failing.

But the fix is not simply to turn strict on, and this is the part the earlier ruling
had wrong. **CI serves no app at all.** `PORTICO_BASE_URL` and
`PORTICO_WEB_SERVER_CMD` are both unset, so with strict on, all 185 would fail on
"no surface" rather than on the handful that are genuinely unbuilt. The 185 is not a
skip ledger. W2's local strict run over HTTPS produced 11 failures against a served
app, and 11 is the shape a real ledger takes.

Two changes, in this order:

1. **Move the condition from `env` to the job, so a missing server cannot green.**
   Put `if: vars.PORTICO_WEB_SERVER_CMD != ''` on the `app` job itself. With no
   server configured the job does not run, and ruling 4's aggregate `gate` sees a
   non-success and reports red. A job that did not run must look like a job that did
   not run. The current shape reports success for the same condition, which is the
   defect.
   This makes the aggregate gate red until CI can serve the app. That is correct and
   it costs nothing, because protection is deliberately not enabled yet.
2. **Then make CI serve the app** (Kestrel against the existing `postgres` service
   in the same job), set the repository variables, drop the condition entirely, and
   run strict unconditionally with ruling 5's ledger measured under app-served
   conditions. Only at that point does the `app` job become a gate.

Today's single legitimate ledger entry is the harness job's 1 skip, the colour-token
spec waiting on the design file.

### 9.3 Still unverified

The `postgres16` job reported success in 33s and the summary shows no suite output.
Its step prints `SUITE <name>: <passes>/<expected> ok` for each of nine suites, 468
expected pass notices in total, so the log either confirms the DB layer is genuinely
validated in CI or shows the suites never ran. 33s is plausible against a native
Linux Postgres service, where the local equivalent runs through Docker Desktop's VM,
so this is a question to answer rather than an accusation. Same for the .NET job's
148 tests. Until both are confirmed, "CI green" is not claimable and PILOT-READINESS
gap 10 is reworded, not closed.

### 9.4 Two cheap fixes while in that file

- Four actions are being forced onto Node 24 because they target the deprecated Node
  20: `actions/checkout@v4`, `actions/setup-node@v4`, `actions/setup-dotnet@v4`,
  `actions/upload-artifact@v4`. A warning now, a failure when the shim is removed.
  Pin each to the current major that targets Node 24, verifying the version rather
  than assuming it.
- The `app` job uploads `app-report` under `if: always()`, so it uploaded a report
  for a run that tested nothing. Make it failure-only and cut retention from 14 days
  to 3. The repository is private as of tonight, so artifact storage now bills
  against the 500 MB included allowance.

---

## 10. Section 9.3 resolved: CI genuinely validates the database and API layers.

Job logs from run 2, `70a9e91`.

`postgres16` ran all nine suites with exact counts and no `::error::` lines:
isolation 10/10, security_003 20/20, hardening_005 12/12, auth_audit_006 7/7,
staff_login_007 21/21, control_coverage 181/181, definer_008 105/105,
write_split_009 77/77, export_job 35/35. That is 468 of 468 expected pass notices,
in 5.3 seconds of wall clock, which is what a native Linux Postgres service does
while the same work crawls through Docker Desktop's VM locally. The 33s job time was
real, not a skipped step.

`dotnet` reported `Failed: 0, Passed: 148, Skipped: 0, Total: 148` in 47s.

**This is the first externally verified green in the project's history.** Every
figure before tonight was produced on the build Mac. The database layer and the API
layer now reproduce on a clean runner from a clean checkout, which is the property
that local runs could never establish.

### 10.1 Reword PILOT-READINESS gap 10

It currently reads that there is no git remote so CI has never run, and that every
green result is local. All three clauses are now false. Replace it with:

> CI runs on every push to `main` and independently reproduces the database layer
> (9 suites, 468/468) and the API layer (148/148) on a clean runner. The six demo
> flows and the authz matrix are **not** exercised in CI: the `app` job serves no
> application, so all 185 of its specs skip. Gap remains open until CI starts the app
> and ruling 9's ledger applies. No longer an owner escalation.

Keep it open, with the scope narrowed. Do not close it, and do not let "CI green"
stand unqualified in a status block while the `app` job proves nothing.

---

## 11. Supervisor assessment, and where the pressure actually goes.

The owner asked that the supervisor be "very hard on other agents" to protect 8 Dec.
Reviewed cycles 3 to 9 and the review files. The instruction is answered, but not
literally, because review strictness is not the constraint and tightening it would
slow the build.

### 11.1 The supervisor is performing. It is not the bottleneck.

- Runs the cycle unprompted, writes status, dispatches without waiting. Cycles 8 and
  9 landed with no owner input.
- Caught two real product defects in W1.1b run 3 (empty password 500, a vacuous
  `NewSubmission` helper), both fixed red-first. The .NET suite went 148 to 218.
- Holds the right blockers: "the supervisor holds Q1-Q2 as blockers (audit
  completeness is never merged on trust)" is section 6 applied correctly.
- Refused a convenient workaround on its own: W2.1 item 12 "is REJECTED, because a
  changed payload would silently create a second registration."
- Mutation discipline is real: 73/79 with every survivor a cut feature, 0 inert.
- Escalated gap 16 under section 1.2 exactly as required.
- Pipelines ahead of need: W5 prerequisites and the 011 contract were written before
  anyone asked.

Reviewers are catching genuine defects on first pass. There is no leniency to fix.

### 11.2 Three real weaknesses, with evidence.

1. **Stale conditional verdicts.** `APPROVE-PENDING-DOCKER` appears on sme-qa in
   both `W2.1-round2.md` and `W1.1b-round2.md`. Docker returned at 20:00 on 26 Nov.
   A conditional approval that nobody converted is the same defect class as a job
   that skips 185 specs and reports green: it looks like a verdict and is not one.
2. **Round count is climbing on the critical path.** W2.1 is at round 3. W1.1b is
   past round 2 with contract rulings issued after run 3. W2.2 round 1 was rejected
   by all three reviewers. PILOT-READINESS costed the remaining work at about 20
   slices with two rounds each, giving roughly 7 working days. At three rounds that
   arithmetic does not close.
3. **Its own escalation trigger has fired twice with no options presented.** Cycles 8
   and 9 both read "LOW for flow 2 by 8 Dec unless W1.1b round 2 lands in one pass."
   It did not land in one pass. Section 1.1 requires that a slice putting the date at
   risk be reported "with the option set." The risk was reported accurately. The
   option set was never produced.

### 11.3 What "harder" means here, and what it does not.

It does not mean more rejections. More rejections means more rounds, and rounds are
the thing eating the date. Put the pressure where it removes rounds without lowering
the bar:

**(a) No stale conditional verdicts, from now.** Convert both outstanding
`APPROVE-PENDING-DOCKER` verdicts to a real APPROVE or REJECT this cycle. A
conditional verdict expires the moment its condition clears, and an expired verdict
blocks the merge.

**(b) Return unreviewed work unreviewed.** The recurring rejection classes are
predictable and self-checkable, and they are consuming reviewer rounds that should
be spent on semantics. From the review files, the repeat offenders are: tests that
cannot fail or that prove the wrong thing (W2.1 round 1 section A, W2.1 round 2
section Q), and incomplete input validation on the same families twice over
(Unicode categories Cf/Zl/Zp/Cs, bidi controls U+202A-U+202E and U+2066-U+2069).
A slice arriving without the section 5.2 self-check complete, including those two
classes, is returned to the agent before any SME looks at it. That spends the
agent's round instead of three reviewers' rounds. This is strictly harder on agents
and strictly cheaper in schedule, which is the combination worth having.

**(c) Round 3 is a dispatch defect, not an agent defect.** When a slice reaches a
third round, the slice was cut too large or its contract was unclear. Re-cut it
smaller and re-dispatch. Do not run a third review round on the same artefact. The
supervisor owns slice size under section 1, so this is its own decision to make and
its own error to own.

**(d) Produce the flow 2 option set this cycle.** Required by section 1.1 and now
two cycles overdue. At minimum: re-cut W1.1b into smaller slices; run W3 against a
stubbed session contract so it stops waiting on W1.1b; cut flow 2's scope to what
the proposal actually commits; move the date. State the cost of each and recommend
one. The owner cannot choose from a risk statement with no options attached.

**(e) The cut list is the valve, and it is untouched.** Section 1 grants authority
over everything on the `SUPERVISOR-DIRECTIVE.md` cut list without asking. Twelve
days out, 0 of 6 flows passing, and nothing has been cut. Either the cut list has
nothing left worth cutting, in which case say so explicitly in the next status
block, or it does, in which case use it now rather than at day ten.

### 11.4 What is not changing.

Section 6 stands in full. The five that never merge on trust stay non-negotiable,
the mutation gate stays the arbiter of whether a wall is load-bearing, and "rounds
are expected, two rounds on a hardening slice is the review working" remains true.
None of the above is licence to merge weaker work faster.

---

## 12. Standing order: continuous operation, zero idle. Supersedes section 3's parallelism cap.

Owner directive, 26 Nov: run the workstreams continuously, at their limit, without
pause. Agents do not tire, so the only thing "non-stop" can mean is that no
workstream is ever idle and no slice ever waits on something already decided. Two
workstreams are idle right now and both have dispatchable work in front of them.

### 12.1 Parallelism cap lifted

Charter section 3 says three at a time, never six. That is replaced: **every
workstream holding an unblocked slice runs concurrently.** The only remaining limit
is the supervisor's own reproduction and review throughput, which it manages by
reviewing in arrival order rather than batching cycles. Section 3's ordering table
still governs which gate unblocks what; it no longer governs how many run.

### 12.2 Pipelining is now required, not optional

No agent waits on a verdict. The moment a slice goes to review, its workstream gets
its next slice dispatched. An agent idle pending review is a dispatch failure.

### 12.3 Dispatch now: W3 stops waiting on W1.1b

W3 has been blocked on W1.1b for three cycles. It should not be. The session
contract is already decided and written down: `W1.1b-round2.md` contract rulings 1
to 5 pin `token_issue`'s return shape, which endpoints move to `AuthDb`, the
per-role EXECUTE lists, and that `AuthDb` subclasses `RequestDb` on a second keyed
data source resolving `session_validate` on its own connection.

W3 starts now against that contract rather than against merged code: the business
portal surfaces, the claim verify and complete screens, the endpoints shaped for
`AuthDb`, and its own tests with session state stubbed. It rebases onto 010 when
W1.1b merges.

If the contract shifts under W3, the supervisor absorbs the integration cost. That
cost is smaller than leaving the longest chain in the build, W1.1b to W3 to flow 2,
idle for another three cycles. Flow 2 is the flow most likely to miss 8 Dec and this
is the only lever on it that does not involve cutting scope.

### 12.4 Dispatch now: W5 starts on its own prerequisites

`W5-prerequisites.md` opens by saying W5 starts by turning its five findings into a
migration contract. That task needs nothing from W3. Dispatch it now:

- the migration contract for `export_request()`, the policy narrowing on
  `export_job` in the shape 009 used for `submission`, audit rows on every state
  change, tenant-scoped short-lived downloads, and the `staff_admin` role gate
  enforced in the database;
- rewrite `[P1]`, `[P2]` and `[P3]` in `export_job_test.sql` red first against the
  current migration, deleting none of them, per that file's own instruction.

Only the download surface needs an upstream workstream. The contract and the test
rewrite are independent and are roughly a slice of work sitting untouched.

### 12.5 Split W2.1 so W4.2 can merge

W4.2 is built and its merge is gated on the W2.1 shell. W2.1 is at round 3,
pre-merge. Merge the shell the moment the shell alone is mergeable, separately from
the remainder of W2.1 if that is what it takes. Holding a built workstream behind an
unrelated round is pure idle.

### 12.6 No cycle ends without a Dispatched line

Section 7 already says this. It is now a hard stop rather than guidance. A cycle
that ends with any unblocked workstream undispatched is an incomplete cycle, and the
supervisor restarts it rather than writing it up.

Do not pause for owner input on anything outside the six section 1 escalations.
Write the status, dispatch, keep going.

### 12.7 What does not change, and will not

Section 6 in full. The five that never merge on trust, the mutation gate as the only
arbiter of whether a wall is load-bearing, red first with the red log committed.

The pace increases by removing idle time and dependency stalls. It does not increase
by lowering the evidence bar, and no reading of this ruling or of the owner's
directive authorises that. A control waved through on 27 Nov that fails on 7 Dec
costs more than the days it saved, because on 7 Dec there is no time left to fix it.
Speed here comes from never waiting, not from trusting.

---

## 13. W8, an independent audit stream. Owner directive, 27 Nov.

The owner asks for a separate window: a team of SDET and inspector agents that
find defects, audit code quality and UI/UX, check that development is on track,
and report to the supervisor, which then dispatches the work. Established as
**W8**, continuous, alongside W6 and W7 in charter §3.

### 13.1 Why it is worth a window

Two defects got past every slice-level review in this project. CI's `app` job
reported success while skipping all 185 of its specs, for weeks, and the
mutation gate had never mutated a single grant or EXECUTE privilege, so every
"gate zero" claim silently excluded the grant-based controls that 008, 009 and
010 rest on. Neither was visible from inside a slice, and neither was anybody's
job to find. That is the class of defect W8 owns.

### 13.2 The agents

In `.claude/agents/`: `audit-lead`, `sdet`, `inspector-code`, `inspector-ux`.
`sdet` may write under `tests/` and `db/tests/` only, to produce a failing test
that proves a finding. Every other agent in the stream is read-only. Nothing in
W8 writes production code, migrations or a fix.

### 13.3 Reporting line

W8 reports to the supervisor and to nobody else. It never dispatches work, never
opens a rework list with a workstream, and never contacts another stream's
agents. The supervisor triages and dispatches, which is both what the owner
asked for and what §1 already requires.

### 13.4 Scope, hard-bounded

Only: the six flows end to end and across slice boundaries; the five that never
merge on trust (§6); every surface W2 to W5 builds, against
`docs/DESIGN-DIRECTION.md`; and whether the claims in `docs/STATUS.md` are true.

Anything else goes to `docs/NOTES.md` as post-v1 debt with the date, and is
never reported for dispatch. §2 cuts everything outside the six flows, and an
unbounded auditor eleven days from the target generates work against cut scope
faster than anyone can decline it.

### 13.5 Output contract

One report per cycle. Ranked worst first. **At most ten findings.** Each one
carries the flow or control it breaks, file and line, a concrete reproduction or
the machine output that shows it, what correct looks like, and a severity. No
findings is a valid and useful report, stated plainly rather than padded.

W8 is explicitly not a second round of SME review on an open slice, not a
re-discovery of what the mutation gate already finds, and not a style critic.

### 13.6 Auditing the claims, not only the code

Every cycle W8 checks the latest status block against machine output: mutant
counts against the committed gate artifacts at the gate's own sha256; `Demo
flows: n of 6` against what the specs assert rather than what they skip; a green
CI run against whether its jobs executed; any `APPROVE-PENDING-x` verdict whose
condition has since cleared; and the `UNAPPLIED` line of this rulings file.

A false line in the status file is high severity. The owner and the supervisor
both steer by that file, and last night it carried a wrong gap-17 conclusion, a
stale "nothing merged" line, and two pending verdicts whose condition had
cleared hours earlier.

### 13.7 What this costs, and the limit on it

W8 produces findings, not merges, so it adds to the supervisor's review queue
without adding throughput. Ruling 11 established that round count is what
threatens 8 Dec. So: the ten-finding cap is a hard cap, and the supervisor may
defer a whole W8 report by one cycle when a merge is in flight, but not two.

The supervisor records on its `Dispatched` line which W8 findings it accepted
and which it deferred. A finding that is neither dispatched nor deferred in
writing is the audit failing quietly, which is the thing W8 was created to stop.

---

## 14. W9, the design window. Owner directive, 27 Nov, built differently from how it was asked.

The owner asks for a window of frontend SME agents, UI/UX designer teams and a
UX auditor, to "fully develop the frontend in parallel", reporting to the
supervisor, which then wires backend to frontend by delegating to other windows.

Established as **W9** in charter §3, with four agents. One part of the request is
deliberately not built, and this section says why on the record.

### 14.1 What is not built: a second window writing frontend code

W2, W3, W4 and W5 are writing frontend code right now. W2.1 merged the shared
shell and the public registration form. W4.2 merged the staff console and queue,
and flows 3 and 4 pass end to end on main. W3.2 is mid-rework on the business
portal. There is no unbuilt frontend to parallelise; there is a frontend in
flight across four workstreams.

A fifth writer on the same surfaces produces exactly the defect this build has
already paid for. `src/Portico.Api/Web/Assets/staff.css` sits beside
`portico.css` today, and `_StaffLayout` had to be dropped for the shared `_Shell`
in W4.2 round 2, because two workstreams styled the same product twice. Adding
another writer makes that worse, and it adds review rounds to the one bottleneck
that ruling 11 identified as the threat to 8 Dec.

Two further constraints rule out "latest techniques" in the sense of a new stack.
`tests/e2e/public-form-errors.spec.ts` and `tests/e2e/staff-queue.spec.ts`
contain tests that pass with JavaScript disabled, and they pass now. Session
cookies are `__Host-` prefixed and there is no client build step. A framework,
client router or bundler introduced eleven days from the target would break the
JS-off tests, the accessibility work proposal §10 commits to, and flow 6. In this
codebase "modern" means modern CSS and correct semantic HTML.

### 14.2 What is built: the authority that was actually missing

`docs/DESIGN-DIRECTION.md` is a standards document, not a set of designs. Until
now each surface has been invented by whichever workstream built it. The cost is
already visible: W3.2 round 1 came back with "staff cannot reach the new pages
from the console" and "flow 2 is not yet one journey in the tests." Those are
information-architecture failures. No agent owned information architecture.

W9 owns it, and it works **ahead** of the builders rather than beside them. A
surface spec exists before the surface is built, so the page arrives closer to
approvable. That reduces review rounds instead of adding them, which is the only
way a new stream helps at this point in the schedule.

### 14.3 The agents

`design-lead`, `ux-designer`, `ui-designer`, `frontend-architect`. Each names the
skills it loads: `design-skills:journey-mapping`,
`design-skills:interaction-design`, `design-skills:ux-writing`,
`design-skills:design-systems`, `design-skills:design-elevation`,
`design-skills:design-critique`, `design-skills:design-ops`,
`anthropic-skills:frontend-design`, `zizi-skills:frontend`, and the Figma tools
where a visual is faster drawn than written.

The UX auditor the owner asked for already exists as `inspector-ux` in W8, and it
audits W9's output independently. `sme-frontend` and `sme-accessibility` review
it in the normal loop. So the full set is present: designers who design, SMEs who
review, and an auditor outside both.

### 14.4 The ownership line, which is the whole point

W9 writes only: `src/Portico.Api/Pages/Shared/**`,
`src/Portico.Api/Web/Assets/portico.css`, `design/portico-tokens.json`,
`docs/DESIGN-DIRECTION.md`, and `docs/design/surface-*.md`.

W9 never writes a feature page. Those belong to the workstream building the flow.
One writer per artefact.

Feature workstreams consume W9's named components rather than inventing their
own. A workstream that needs a component W9 has not built requests it; it does
not add a second layout or a second stylesheet.

### 14.5 Reporting line

W9 reports to the supervisor, which delegates implementation to W2 to W5. W9
never hands work to a workstream directly. This is what the owner described and
what §1 already requires.

### 14.6 First task, corrected

**Not** the `staff.css` fold. That was this ruling's first draft and it was the
wrong call: it is cosmetic debt, flows 3 and 4 pass on main today, and touching
the stylesheet they render through risks un-passing the only two flows that
currently work, for zero demo value. Deferred to after 8 Dec, or taken only if
W6's a11y-flake work is already in that area.

The first task is the surface specs for what is **not yet built**: the business
portal and claim screens (W3), and export (W5). No regression risk, and it is
where a spec actually saves review rounds.

### 14.8 Two guards on W9, because it can do damage

**A shell change risks every flow at once.** `frontend-architect` writes
`Pages/Shared/**` and `portico.css`, which every surface renders through. Flows 3
and 4 pass on main and a shell regression un-passes them. So: no shell change
merges without the full e2e suite green **on the served app**, not the harness
alone, plus `sme-accessibility` on anything touching focus order or an error
surface. Shell slices stay small enough to review in one pass; a large one is
unreviewable and risks all six flows simultaneously.

**A spec never blocks a builder who is ready.** W9 works ahead, not in the way.
W3.2 is mid-rework with 11 open blockers; it finishes on its current list and
does not wait for a spec. Specs apply to surfaces not yet built. If the
supervisor ever has to choose between dispatching a ready slice and waiting for a
spec, it dispatches the slice and W9 specs the next one. A design stream that
gates the critical path has inverted its own purpose.

**W9's review output is capped like W8's.** `design-lead` reviewing built
surfaces against specs is a round-producing activity. Same rule as ruling 13.5:
at most ten findings per cycle, ranked by what a buyer sees in the demo, and no
findings is a valid report.

### 14.7 Sequencing

Do not redesign flows 3 and 4; they are on main and passing. Specs are needed
for what is coming and has none: the business portal and claim screens (W3), and
export (W5).

---

## 15. Communication topology. Who may speak to whom, and about what.

Asked by the owner, 27 Nov, about W9. The answer applies to every window, so it
is written once here and governs W2 to W9.

### 15.1 There is no message bus. The repository is the channel.

Each window is a separate session in a separate worktree. No window can send a
message to another; there is nothing to send it over. "Speaking" between windows
means exactly two things: a committed artefact that another window reads, and a
dispatch prompt the supervisor writes. Any topology described here is really a
rule about what gets committed and who acts on it.

### 15.2 Reading is direct, unrestricted, and encouraged

Every window reads every committed document, with no routing and no permission:
`docs/design/surface-*.md`, the component inventory, migration contracts, review
lists, `DESIGN-DIRECTION.md`, `STATUS.md`, this rulings file, another
workstream's code.

This needs saying because rulings 13 and 14 told W8 and W9 to "never contact
another stream," and that could be misread as "do not read their work." The
opposite is intended. W3 reads W9's spec straight from the repository and builds
from it; that is the mechanism, not a workaround. A spec nobody reads without
being told to is a spec that does nothing.

### 15.3 Asking, assigning, rejecting and escalating go through the supervisor

Only the supervisor dispatches work, and that is §1, not a new rule. So:

- W9 does not hand a spec to W3 as an instruction, or open a rework list with it.
- W8 does not take a finding to the workstream that caused it.
- No window rejects another window's work. Findings go to the supervisor, which
  decides.
- A workstream needing a component W9 has not built requests it through the
  supervisor, and does not build its own.

Nothing here lets a window negotiate a standard with another window. That is the
reason for the shape: two streams agreeing to lower a bar between themselves is
precisely what a single decision-maker prevents.

### 15.4 W8 and W9 are peers, and neither outranks the SMEs

`inspector-ux` audits W9's output. `design-lead` reviews built surfaces against
W9's specs. Neither has authority over the other, over a feature workstream, or
over `sme-accessibility`, whose WCAG findings remain authoritative. When they
disagree the supervisor arbitrates, exactly as §5.5 already has it arbitrating
between SMEs.

### 15.5 The W8 and W9 overlap, bounded

Both look at surfaces, so without a line they report the same thing twice and
charge the supervisor twice for it. The line:

- `design-lead` asks **"was what we specified actually built?"** Conformance to
  the spec.
- `inspector-ux` asks **"does this work for a person, and is the spec itself
  wrong?"** It is free to find that the specification is the defect, which is the
  reason an independent auditor exists at all.

They do not both review the same surface in the same cycle.

### 15.6 The combined finding budget

Ten findings from W8 and ten from W9 is twenty reports per cycle arriving at the
one reviewer that ruling 11 identified as the constraint on 8 Dec. So when both
are at their cap, the supervisor takes W8's first, because defects outrank
polish, and may defer W9's report by one cycle. Not two.

---

## 16. Windows coordinate directly. Supersedes 15.3.

The owner is right and ruling 15.3 was over-restrictive. Routing every question
between nine windows through the supervisor makes it a relay, and ruling 11
already established the supervisor's queue as the one constraint on 8 Dec. A
topology that adds load to the constraint to protect something already protected
elsewhere is a bad design.

### 16.1 Why the restriction was unnecessary

The supervisor's control point is the **merge gate**, not the conversation.
Nothing reaches `main` without the supervisor reproducing it on a trial merge
(§5.3), the SMEs reviewing it (§5.4), and the mutation gate proving the controls
load-bearing. The thing 15.3 was guarding against, two windows quietly agreeing
a lower standard, cannot survive any of those three. The conversation was never
what was holding the line.

### 16.2 What goes direct, from now

Windows ask each other for things, answer each other, and hand artefacts over
directly, through `docs/coordination/`. W2 asks W9 for a component. W5 asks W2
about the upload contract. W9 asks W4 which console entry point a new page should
hang off. No relay, no waiting for a cycle boundary.

The mechanism is a committed file per thread, since the repository is the only
channel: `docs/coordination/<from>-to-<to>-<topic>.md`, with a `Status:` line,
answered by appending to the same file. `docs/coordination/README.md` has the
convention.

**A request never blocks.** If an answer has not arrived by the time you need it,
proceed on your best reading, record that reading in the file, and carry on. The
point is removing a stall.

### 16.3 What still does not go direct

- **No window approves another's work.** Agreement between windows is not a
  merge. Only the supervisor merges.
- **No window rejects another's work.** A finding or an objection is advice until
  the supervisor rules on it. Nobody can stop another window's slice.
- **One writer per artefact.** You may ask the owner of an artefact to change it.
  You may not change it yourself. Rulings 14.4 and this clause are unchanged.
- **W8's findings still go up, not sideways.** An auditor that negotiates with
  the audited has stopped auditing. W8 may ask factual questions in
  `docs/coordination/`; defects go to the supervisor.
- **Escalations go up.** The six in §1 reach the owner through the supervisor.

### 16.4 The supervisor still sees everything

`docs/coordination/` is committed and the supervisor reads the whole directory
each cycle. Direct coordination is visible coordination, which is why it is safe.
It is also evidence: when a slice arrives built on an assumption, the thread
shows what was asked and what was answered.

### 16.5 Dispatch is unchanged

The supervisor still decides which slice each window starts, still cuts slices,
still rejects and reworks, and still writes the status file. §1 is untouched.
Windows now coordinate on the work they already have; they do not assign
themselves new work.

---

## 18. Model tiering. Owner directive, 27 Nov.

Upper models for judgment, lower models for execution. Set in each agent's
frontmatter so it applies wherever the agent is spawned.

**Opus — the seats that decide, or that find what nothing else will:**
`supervisor` (cuts slices, arbitrates, merges), `sme-security`, `sme-database`,
`audit-lead` (W8), `design-lead` (W9).

**Sonnet — build to a contract, or review within a named scope:**
`sme-qa`, `sme-api`, `sme-accessibility`, `sme-frontend`, `inspector-code`,
`inspector-ux`, `sdet`, `ux-designer`, `ui-designer`, `frontend-architect`.

### 18.1 The rule, and why it is not symmetric

Downgrade builders. Do not downgrade reviewers or the supervisor.

A weaker builder produces work that gets rejected: the round is spent, the system
catches it, nothing ships wrong. A weaker reviewer produces a **false approval**,
and nothing in the build catches that. The mutation gate proves a control is
load-bearing; it cannot tell you a reviewer missed a logic flaw or a contract
violation. Section 6 says five things never merge on trust, and that promise is
worth exactly as much as the model making the call.

So rejection is recoverable and false approval is not, and the tiering follows
that asymmetry rather than a cost curve.

### 18.2 Nothing is on the smallest tier

Every agent here either produces something that merges or gates something that
merges. `sdet` in particular stays on sonnet: its job is a test that fails **for
the right reason**, and this build has already rejected six tests that passed
against broken implementations. A cheaper vacuous test costs more than it saves.

### 18.3 Where the saving actually comes from

Most agents move from opus to sonnet, and most of the build's token volume is
implementation, not judgment. The five seats left on opus are the ones that run
least often and decide most.
