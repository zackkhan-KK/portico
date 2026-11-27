# Deploying Portico: one Linux VM, Docker Compose

Owner ruling 1 (PILOT-READINESS gap 9). This directory builds the deployment and proves it locally. **Nothing here deploys anything**: there is no cloud account, no
registry push and no remote host. Every proof runs on a developer machine under its own Compose project and tears down after itself.

| File | What it is |
|---|---|
| `Dockerfile` | Three targets: `app` (non-root uid 10001, read-only root, a health check), `migrate` (postgres:16 client + migrations + seed), `build`. |
| `compose.yaml` | `db` (Postgres 16), `migrate` (one-shot), `clamd` (ClamAV sidecar), `app`, and the named volumes `pgdata`, `attachments`, `keys`, `outbox`, `clamav`. |
| `.env.example` | Names only. Copy to `deploy/.env` (git-ignored, mode 600) and fill in. |
| `migrate.sh`, `healthcheck.sh`, `clamd.conf` | The migration job, the container health check, the scanner's settings. |
| `backup.sh`, `restore.sh` | `pg_dump` + roles + the three app volumes; restore into a fresh stack and verify. |
| `proof/` | The proofs (`prove.sh`, `run-tier.sh`, `make-tree.sh`, `clamd-pdf-probe.py`). Logs are in `artifacts/w6/deploy-1/`, each starting with `git rev-parse HEAD`. |

## Quick start

```
cp deploy/.env.example deploy/.env && chmod 600 deploy/.env    # fill in every CHANGE_ME (openssl rand -base64 36 | tr -d '/+=' | cut -c1-32)
docker compose -f deploy/compose.yaml --env-file deploy/.env up -d --build --wait
```

`up --wait` returns only when `db` and `clamd` are healthy, `migrate` has exited 0 and `app` is healthy. Always `--build` (or `docker compose build`) before a
manual `docker compose run migrate`: a stale `migrate` image is an old script (it is how the T2 proof first met a seed collision; see "The seed").

**TLS is not in this stack.** The app listens on plain HTTP on `127.0.0.1:${PORTICO_PORT}`. A TLS-terminating proxy on the VM (outside this repository) forwards
`https://<tenant>.<base domain>` to it, passes `Host`, and sets `X-Forwarded-Proto`. The staff and portal cookies are `__Host-` cookies and need HTTPS in the browser.

## What the stack guarantees

- **One app instance.** The invitation throttle is in memory, so N instances multiply its limits (gap 9a). Scale up, not out, until that moves to the database.
- **Hardening.** User 10001, `read_only: true` (writes only `/tmp` tmpfs and the three volumes), `cap_drop: ALL`, `no-new-privileges`, attachments volume mode 700.
- **`init: true` on the app, and why.** As PID 1 the .NET runtime ignores the abort signal an unhandled start-up exception raises: a refusing app spun at 100% CPU,
  stayed "running" and served nothing. With an init process the container exits 134, `restart: unless-stopped` retries, and a bad configuration is visible.
  The red record is `artifacts/w6/deploy-1/t0-refuse-red-no-init.txt` (without init the same missing setting "DOES NOT REFUSE"); `t0-refuse.txt` is the green.
- **Fail-closed scanning.** The app is unhealthy until clamd answers a PING; a download of a file that is not `clean` is refused. With clamd down an upload is stored
  `pending`, is never downloadable, and becomes `clean` once clamd is back (`artifacts/w6/deploy-1/t1-clamd-down.txt`, against the staff-triggered scan W2.2 has; re-prove
  when the scan worker lands).
- **Three logins, three passwords.** `portico_app` (requests), `portico_auth` (sign-in, after migration 010), `portico_scanner` (the scan worker, after 011). The migration
  job refuses a placeholder, a short or a shared password, and fails if any `portico_%` role has SUPERUSER or BYPASSRLS. The migrations run as the real `postgres` superuser.

## Configuration, and whether the app refuses to start without it

Outside Development the app must refuse to start when a required value is missing. Proved per key by `prove.sh refuse` (the container is started with that one variable
removed and must exit; logs `t0-refuse.txt`, `t1-refuse.txt`, `t2-refuse.txt`). Each line below was run on the tree that has the key.

| Setting (compose env) | From | Refuses when missing? |
|---|---|---|
| `ConnectionStrings:App` | `POSTGRES_DB`, `PORTICO_APP_PASSWORD`, pool | yes (main, W2.2, W1.1c) |
| `ConnectionStrings:Auth` | `PORTICO_AUTH_PASSWORD`, pool | yes (W1.1c) |
| `ConnectionStrings:Scanner` | `PORTICO_SCANNER_PASSWORD`, pool | not tried: the role exists only after 011 (not in any tree proved so far) |
| `DataProtection:KeysPath` | `keys` volume `/data/keys` | yes (main, W2.2, W1.1c) |
| `Public:BaseUrlTemplate` | `https://{tenant}.${PORTICO_BASE_DOMAIN}` | yes (W1.1c) |
| `Mail:OutboxPath` | `outbox` volume | yes (W1.1c) |
| `Attachments:RootPath` | `attachments` volume | yes (W2.2) |
| `Attachments:IpHashKey` | `ATTACHMENTS_IP_HASH_KEY` (32+ chars) | yes (W2.2) |
| `Scanner:Clamd:Endpoint` | `tcp://clamd:3310` | **NO.** W2.2 defaults to `tcp://127.0.0.1:3310`. The deployment still fails closed: the app's health check pings clamd, so it is unhealthy, and uploads stay `pending`. |
| `Intake:BodyDeadlineSeconds` | `INTAKE_BODY_DEADLINE_SECONDS` | **NO.** The app defaults to 300 s. Compose requires the variable, so a deployment cannot forget it; the app would not notice. |

Neither W2.2 nor main logs `Attachments:RootPath` or `Intake:BodyDeadlineSeconds` at start-up, so the count probe (`bin/count-probe.sh`) cannot verify them on a served app.

## The seed

`PORTICO_SEED_FILES` is set only by the proof overlay. A pilot loads its tenants another way. When it is set, `migrate.sh` seeds ONLY a database with no tenant, and loads
the files in ONE transaction, so a seed that fails half way leaves nothing and the next run seeds again instead of skipping a half-seeded database.
`prove.sh seed-once` shows it on a populated database: with the guard removed the job exits 3 on `tenant_slug_key` (red); the real script prints "seed skipped" and changes
nothing (green); a half-failing seed leaves 0 tenants, the fixed seed loads once, and a re-run skips (`artifacts/w6/deploy-1/t2-seed-once.txt`, also `t0-`, `t1-`).

## Connection pools (gap 22)

Postgres runs with `max_connections=100` (set in `compose.yaml`, not the image default) and `idle_in_transaction_session_timeout=6min` (above the 300 s body deadline: a
transaction a dead client left open is ended instead of holding a slot and locks). One app instance:

| | pool | |
|---|---|---|
| App (`portico_app`) | 30 | each in-flight upload pins one for the whole body, up to the body deadline |
| Auth (`portico_auth`) | 10 | |
| Scanner (`portico_scanner`) | 4 | |
| **pools** | **44** | |
| reserve | 20 | `superuser_reserved_connections` 3, the migration job, `pg_dump`, an operator's `psql`, monitoring |
| limit | 80 | `max_connections` - reserve |

The rule: **App + Auth + Scanner <= max_connections - 20.** 44 <= 80, headroom 36. A second app instance, or a bigger pool, must keep the rule; change the numbers in
`deploy/.env` (`PORTICO_APP_POOL`, `PORTICO_AUTH_POOL`, `PORTICO_SCANNER_POOL`) and re-run `prove.sh pool-budget`, which reads the pools from the running containers and the
limit from the running database (`artifacts/w6/deploy-1/t*-pool-budget.txt`). Pool members open lazily, so the live count is a floor.

## Backup and restore

```
deploy/backup.sh /var/backups/portico/2026-11-27       # a new directory, mode 700; safe on a running stack
deploy/restore.sh /var/backups/portico/2026-11-27      # into a FRESH stack (new volumes); verifies, exit 0 only when it all matches
```

A backup is `pg_dump -Fc`, the roles (no passwords), and tar files of the three volumes with owners and modes, plus a manifest (row counts, schema md5, file checksums) and
`SHA256SUMS`. **The `keys` volume must be restored with the database**: staff TOTP secrets and sign-in cookies are protected by that key ring. The backup holds personal data and
submitted documents: keep it as private as the database and copy it off the VM. **A backup that has not been restored is a hope.** Test a restore into a scratch stack after the
first backup and then on a schedule; `artifacts/w6/deploy-1/t1-backup-restore.txt` shows one (counts, schema md5 and attachment checksums equal, app healthy), and
`t1-restored-download.txt` and `t1-specs.txt` show a document downloading and the strict F1/F6/public-form specs passing against the restored stack.

## Monitoring (what to watch; no vendor)

Alert on these, from the VM, with whatever you run:

1. **App health.** `docker inspect -f '{{.State.Health.Status}}' portico-app-1` is `healthy`; restarts (`.RestartCount`) not climbing. The check sends a tenant Host and also needs clamd.
2. **ClamAV signature age.** `docker exec portico-clamd-1 clamdscan --version` prints `ClamAV <version>/<db version>/<build date>`: alert when the date is more than 2 days old (the
   sidecar updates itself with `freshclam` and needs outbound access to the ClamAV mirrors; a stale database scans clean what it does not know). A clamd that is down makes uploads
   pile up as `pending`, never wrong, but they do not clear.
3. **Scan backlog.** `select scan_status, count(*) from submission_document group by 1;` : `pending` that does not fall, and any `infected` (someone should look).
4. **Connections.** `select usename, count(*) from pg_stat_activity group by 1;` against `max_connections` (100): alert at 70; any `idle in transaction` older than a minute.
5. **Disk.** `pgdata`, `attachments` and the backup directory (`docker system df -v`); alert at 80% of the volume.
6. **Backups.** Age of the last backup (alert at 26 h for a daily one) and of the last test restore (alert at 35 days).
7. **Errors.** `docker logs portico-app-1` for unhandled exceptions; the audit log for repeated failed sign-ins or `document.scan_failed`.
8. **The proxy's certificate expiry** (outside this stack).

## Running the proofs

```
deploy/proof/run-tier.sh t0 up migrate-twice seed-once pool-budget provision ledger refuse refuse-no-init   # main: 9 migrations
deploy/proof/run-tier.sh t1 up seed-once pool-budget provision clamd-down backup-restore restored-download specs refuse refuse-no-init   # W2.2: attachments, clamd
deploy/proof/run-tier.sh t2 up migrate-twice seed-once pool-budget refuse refuse-no-init                    # W1.1c: 010/990, portico_auth
```

Each tier is `git archive <branch>` plus this directory's `deploy/` (`proof/make-tree.sh`), and every log names its tree, the deploy commit and the time. They need Docker and
Node; the served ledger run needs the tests' `npm ci`. The proof overlay (`compose.proof.yaml`) publishes the database, serves HTTPS with a throwaway certificate and loads the
two seed tenants: it is never part of a deployment.
