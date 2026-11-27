# Owner rulings, 26 Nov 2026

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
