From:    W6
To:      Supervisor
Status:  OPEN
Blocks:  nothing. Branch w6/self-hosted-runner (tip 85831362 plus this report and its evidence) is ready to trial-merge.
         Main is red on billing until it merges.
Asked:   28 Nov

# Self-hosted runner: owner directive items 1-9

## The proof run

Run 46100501102, workflow_dispatch on `85831362`, every job on `portico-mac-Zacks-MacBook-Pro`.
Evidence: `artifacts/w6-runner/ci-run-46100501102.log`.

| Job | Result |
| --- | --- |
| postgres16 | 9 suites at exact counts, 468/468 (10, 20, 12, 7, 21, 181, 105, 77, 35). rollback_008 and rollback_009 ok. 8000/300 reconcile. Repeatability ok. |
| dotnet | 612/612, 0 skipped. That is main's count at the branch point; main is 625 since W10.2. |
| app | 181 passed, 119 skipped. The skip ledger is exact: "the skipped set equals the ledger exactly". Same as main (181/119/0). |
| mutation | 79 mutants: 73 killed, 6 survived (equal to the ledger), 0 inert, 0 infra. Same as main. |
| harness | 204 passed: main's 201 plus 3 new, see change 6. |
| gate | success, with the aggregator unchanged. |
| billable | `{}`, so no hosted minutes. Run time 12.5 min, one job at a time. |

`bin/check-registration.sh` is byte-identical to main and passes.

## Changes

1. **Runner.** `bin/install-runner.sh` installs v2.338.2 with a pinned sha256 as a user LaunchAgent,
   label `portico-mac`, and it is online now. `docs/SELF-HOSTED-RUNNER.md` covers install, the
   security boundary and rollback.
2. **Workflow.** All seven jobs are on `[self-hosted, portico-mac]`, including gate and ledger-red,
   so nothing can bill.
3. **A new cluster per job replaces `services: postgres`.** `bin/pg16-throwaway.sh start|stop` runs
   `initdb` with the pinned Homebrew 16 binaries. `postgres` is the bootstrap superuser with a random
   password, on 127.0.0.1 and a free port. Before marking the cluster, the script proves the port
   answers with this data directory's system identifier. This departs from the owner's message, which
   set the runner to `127.0.0.1:5432` and user `zackkhan`; see finding 1. The owner's cluster is left
   untouched.
4. **Docker** is still required (Testcontainers). `install-runner.sh --check` verifies it.
5. **`bin/dev-up.sh`** uses a Postgres already answering on PGPORT (checked with `pg_isready`) and
   does not start compose.
   - Red at `26e1edba`: `artifacts/w6-runner/red-dev-up.log`. Green:
     `artifacts/w6-runner/green-repeatability.log`.
   - `--reset` against an existing server is refused.
6. **Two new checks.**
   - `db/tests/repeatability_check.sh` runs in postgres16. It runs dev-up twice on one server and
     requires no `docker compose` call, the same counts, and the same databases, roles, schema hash
     and row counts. Its own red, a planted leftover database:
     `artifacts/w6-runner/red-repeatability-selftest.log`.
   - `tests/harness/workflow-runner.spec.ts` requires every job on the runner and no `setup-node`
     cache. Red against main's workflow: `artifacts/w6-runner/red-green-workflow-runner-spec.log`.
7. **App job.**
   - Port 7643, because `ci-local.sh` uses 7443. A step fails the job if the port is already taken.
   - `sudo tee /etc/hosts` is replaced by a resolution check (macOS resolves `*.localhost`).
   - `PGPORT` replaces the hardcoded 5432.
8. **Two failures on the first two runs, fixed and kept as reds.**
   - Under launchd, postgres died with "postmaster became multithreaded during startup" because the
     service has no locale (run 46099094797). Fixed in the script and in the runner's `.env`.
   - The start loop retried 20 ports for a failure that had nothing to do with ports. It now fails on
     the first attempt with the server's reason.
9. **Minutes.** Every job of the proof run reports `billable {}`, so the per-run proof is done.
   Account-level confirmation needs the `user` token scope, which this token lacks. That is an owner
   action: `gh auth refresh -h github.com -s user`, or Settings → Billing.

## Findings

1. **P1. `127.0.0.1:5432` on the build Mac is not the Homebrew server.**
   - Its log: `could not bind IPv4 address "127.0.0.1": Address already in use`. It serves `::1` and
     `/tmp` only.
   - Lima holds 127.0.0.1:5432, and another project's container holds `*:5432`.
   - The owner's runner settings (`PGHOST=127.0.0.1 PGPORT=5432`) would have reached another server.
     The marker guard would have refused it, so every job would have been red.
   - Any window that assumes `localhost:5432` is the Homebrew cluster may be reaching a different
     server depending on IPv4 or IPv6. The stray `portico`, `portico_t_rollback_*` databases on it
     suggest this has already happened.
   - PG* in the runner's env file is unused. Recommend the owner remove it.
2. **P1. On this Mac, Docker Desktop does not refuse a taken port.**
   - It publishes `*:PORT` beside a native `127.0.0.1:PORT`, so one port gives two system identifiers
     (proof in `red-dev-up.log`).
   - The "dies on a bind error" premise is Linux behaviour. Here dev-up silently made a second server.
     Fixed.
   - Related: b9514ec7's note "its container never started on port 55472" has the same shape.
3. **P1, closed. The first run uploaded 9.9 GB of the user's `~/.npm` to the Actions cache.**
   - `setup-node`'s `cache: npm` caches `~/.npm`, which is 30 GB and shared by every project on the
     machine. It went into the repository's Actions cache on my branch.
   - I deleted that entry (main's 18 MB Linux entry is kept), removed the caching, and added a spec
     against it.
   - The owner should know that other projects' package cache sat in this repository's Actions
     storage for about 20 minutes.
4. **P2. The runner runs as the build Mac's user,** with that user's home directory, keychain and
   Docker. That is safe only while the repository is private, has one collaborator, and fork PRs do not
   run workflows. If any of those changes, move the runner to a dedicated macOS account first.
5. **P2. CI is serial and stops when the Mac sleeps.** A full run takes about 12 min. Queued jobs wait
   and do not fail. A second runner would halve that; not done.
6. **Ruling 17 does not exist.** The owner's prompt cites "rulings 4, 5, 9 and 17", but
   `owner-rulings-2026-11-26.md` goes from 16 to 18. I treated the pasted directive as the ruling.
   The tracker should say so.

## Merge order with w6/serve-guard.3.1

Merge `w6/serve-guard.3.1` first, then this branch. Both edit the `postgres16` job of `.github/workflows/portico-tests.yml`, and four lines conflict textually:

- `psql -q -c "create database $db" postgres` inside `run_suite`;
- `psql -q -c "create database portico_t_rollback_008" postgres`;
- `psql -q -c "create database portico_t_rollback_009" postgres`;
- `psql -q -c "create database portico" postgres` in the "Migrations and Lake Forest seed" step.

serve-guard.3.1 replaces each with `../bin/create-rig-database.sh <name>`. Resolve by taking those four lines from serve-guard.3.1 and keeping everything else of this branch (the `pg16-throwaway.sh start` step, the `runs-on` lines, the `PGPORT` changes). Nothing else in the two diffs overlaps. This branch's per-job cluster is fresh and marked, so the `bin/create-rig-database.sh` calls pass the guard unchanged.

## Not progressed this session

deploy-1.3, serve-guard.3.1 and the a11y-sweep teardown flake are unchanged and still queued.

## Rollback

`docs/SELF-HOSTED-RUNNER.md` §Rollback: revert the workflow commit, then optionally run
`bin/install-runner.sh --remove`.
