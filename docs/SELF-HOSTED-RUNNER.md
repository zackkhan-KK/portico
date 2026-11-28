# Self-hosted CI runner (build Mac)

Owner directive, 27 Nov: zero GitHub Actions spend on the private repository, permanently. Every job in
`.github/workflows/portico-tests.yml` runs on one self-hosted runner on the build Mac, label `portico-mac`.
Every `runs-on` is `[self-hosted, portico-mac]`, so no job can fall back to a billed hosted runner. Owner: W6.

## Install (once)

```
bin/install-runner.sh --check    # prerequisites only
bin/install-runner.sh            # download, verify, register, install and start the service
```

What it does:

- downloads runner v2.338.2 for osx-arm64 and refuses it unless its sha256 equals the one pinned in the script;
- registers it as `portico-mac-<LocalHostName>` with label `portico-mac`, using a one-hour registration
  token from `gh`; the token is never written down;
- installs it as a **user LaunchAgent** (`./svc.sh install`, no sudo), so it starts at login and has the
  user's Docker Desktop socket;
- waits until GitHub reports the runner online with the label.

It lives in `~/actions-runner-portico`, outside the repository. You need four things on the machine:

- `gh` with admin on the repository;
- Docker Desktop running, because `dotnet test` starts its own `postgres:16` through Testcontainers.
  Docker stays required;
- Homebrew `postgresql@16`, binaries only;
- `dotnet`.

To upgrade, bump `VERSION` and `SHA256` in the script (from the release notes' `BEGIN SHA osx-arm64`
line), run `--remove`, then install again.

## Postgres: a new cluster per job, not the server on 5432

Each job that needs a database runs `bin/pg16-throwaway.sh start "$RUNNER_TEMP/pg16"` and, as its last step
under `if: always()`, `bin/pg16-throwaway.sh stop`. The start script does this:

- `initdb` with the pinned Homebrew 16 binaries. It refuses any other major version.
- `postgres` is the bootstrap superuser (oid 10), as migration 008 requires, with a random password per
  job. The password is masked in the log.
- Listens on `127.0.0.1` and a free port in 20000-29999, with no unix socket.
- Checks that the server answering on that port has **this data directory's** system identifier.
- Marks the cluster as a throwaway and exports `PG*` to the following steps.

Why not the long-lived Homebrew server, which is also marked and proven:

1. **`127.0.0.1:5432` is not that server.** Its log reads `could not bind IPv4 address "127.0.0.1": Address
   already in use`, and it serves only `::1` and `/tmp/.s.PGSQL.5432`. Another process (Lima) holds
   127.0.0.1:5432, and a container from another project publishes `*:5432`. A runner set to
   `PGHOST=127.0.0.1 PGPORT=5432` would talk to some other server.
2. **Shared names.** `setup.sh` and the CI suites drop databases by fixed name (`portico`,
   `portico_t_<suite>`). A CI job and a window's local run on one server destroy each other's work.
3. **Leftovers block the next run.** A failed suite keeps its database for inspection, and the throwaway
   guard refuses to mark a server that is not fresh. Leftovers on a long-lived server would pile up.

A per-job cluster gives the same contract the service container gave: created for this run, marked by
its creator, gone afterwards. It takes about two seconds to start.

The long-lived server still matters locally. `bin/dev-up.sh` now uses a Postgres that is already listening
on `PGPORT` instead of starting the compose one beside it. On this Mac, Docker Desktop does not refuse
such a port: it starts a **second** server, and 127.0.0.1 and ::1 then reach different system identifiers
on the same port (`artifacts/w6-runner/red-dev-up.log`). To use the Homebrew server, reach it through the
socket: `PGHOST=/tmp PGPORT=5432 PGUSER=<you> bin/dev-up.sh`.

`db/tests/repeatability_check.sh` runs in the `postgres16` job, so repeatability on one server is a test,
not an assumption. It runs `dev-up.sh` twice, back to back, on one server, and requires all of these:

- no `docker compose` call;
- the same 9 suite counts both times;
- the same databases, roles, schema hash and per-table row counts after the second run as after the first.

## The app job on the Mac

- **Port 7643, not 7443.** `bin/ci-local.sh` serves on 7443, and a local reproduction must not answer this
  job's ready probe. A step fails the job if anything already listens on the port.
- **No `/etc/hosts` edit.** macOS resolves `*.localhost` itself, and there is no non-interactive sudo.
  A step checks that both tenant hosts resolve to loopback.

## Security boundary

The runner runs as the build Mac's user. It can read that user's home directory and keychain, and it can
use Docker, which holds other projects' containers. Anything a workflow runs, it runs with those rights.
That is acceptable only because of three settings, all checked 27 Nov:

- the repository is private;
- it has one collaborator, the owner;
- fork pull requests from a private repository do not run workflows unless the owner enables that.

Keep all three. If a collaborator is added, or the repository goes public, move the runner to a dedicated
macOS account first. Never enable "Run workflows from fork pull requests".

## Operating it

- **One runner runs one job at a time,** so a push queues its jobs: harness, dotnet, postgres16, app,
  mutation, then gate.
- **State:** `cd ~/actions-runner-portico && ./svc.sh status`. Logs are in `_diag/`. GitHub's view:
  `gh api repos/kodekinetics79/Portico/actions/runners`.
- **When the Mac sleeps, CI stops.** Jobs wait in the queue; nothing fails. Wake the Mac or keep it awake
  during the build (`caffeinate -s`).
- **Orphan processes** (the served app, a cluster whose stop step never ran) are killed by the runner at
  the end of the job. Leftover data directories are deleted with `RUNNER_TEMP`.

## Rollback

1. In the workflow, change `runs-on: [self-hosted, portico-mac]` back to `runs-on: ubuntu-latest`.
2. Restore the four `services: postgres` blocks and the `Mark this job's postgres service` steps from
   `git show main~:.github/workflows/portico-tests.yml`.
3. Optionally, `bin/install-runner.sh --remove`.

Hosted runners then bill again.
