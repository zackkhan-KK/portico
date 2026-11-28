# Deploying Portico: one Linux VM, Docker Compose

Owner ruling 1 (PILOT-READINESS gap 9). This directory builds the deployment and proves it locally. **Nothing here deploys anything**: there is no cloud account, no
registry push and no remote host. Every proof runs on a developer machine under its own Compose project and tears down after itself. These are **pilot gates, not demo gates**.

| File | What it is |
|---|---|
| `Dockerfile` | Three targets: `app` (non-root uid 10001, read-only root, a health check), `migrate` (postgres client + migrations; no seed), `build`. Base images pinned by digest. |
| `compose.yaml` | `db`, `migrate` (one-shot), `clamd`, `app`; three networks (`dbnet`, `scannet`, `edge`); volumes `pgdata`, `attachments`, `keys`, `outbox`, `clamav`. |
| `compose.legacy-inprocess-scanner.yaml` | LEGACY overlay for source trees OLDER than W2.4 (no `--role scanner`), used only to prove them. `check-config.sh` refuses it as a production combination. |
| `proof/pilot-preflight.sh` | The operator's GO-LIVE step on the pilot VM (see "Before go-live"). |
| `proxy/Caddyfile` | The REFERENCE TLS proxy (runs on the VM, outside the stack). |
| `.env.example` | Names only. Copy to `deploy/.env` (git-ignored, mode 600) and fill in. |
| `migrate.sh`, `healthcheck.sh`, `clamd.conf` | The migration job, the container health check, the scanner's settings. |
| `backup.sh`, `restore.sh` | Encrypted backup (age), restore that decrypts, verifies and refuses. |
| `check-scanner.sh` | Deploy check: clamd refuses a password-protected PDF (`AlertEncrypted yes`). Fails when it is off. |
| `proof/` | The proofs (`prove.sh`, `run-tier.sh`, `make-tree.sh`, `check-config.sh`, ...). Logs are in `artifacts/w6/deploy-1/`, each starting with `git rev-parse HEAD`. |
| `compose.proof.yaml` | PROOF OVERLAY, never a deployment: publishes the database, loads the seed, and puts the reference proxy in front of a plain-HTTP app. |

## Quick start

```
cp deploy/.env.example deploy/.env && chmod 600 deploy/.env    # fill in every CHANGE_ME (openssl rand -base64 36 | tr -d '/+=' | cut -c1-32)
docker compose -f deploy/compose.yaml --env-file deploy/.env up -d --build --wait
deploy/check-scanner.sh                                         # after every deploy: exit 0 or it is not safe to take uploads
docker compose -f deploy/compose.yaml --env-file deploy/.env rm -f migrate   # the exited one-shot holds the superuser password in its environment; remove it once the stack is up
deploy/proof/pilot-preflight.sh                                 # ON THE PILOT VM, before go-live: must print PILOT PREFLIGHT: PASS (see "Before go-live")
```

## Before go-live (the pilot VM): `deploy/proof/pilot-preflight.sh` MUST PASS

The proofs here ran on macOS with Docker Desktop. **Linux was NOT MEASURED**, and two things only a Linux host can show are what the app sees as the proxy's address on the published port (Docker
Desktop's userland proxy and a Linux bridge present different peers) and whether the app's port is really bound to loopback only. So the go-live step is the operator's: on the pilot VM, with the stack up and the production TLS proxy
running in front of `127.0.0.1:$PORTICO_PORT`, run `deploy/proof/pilot-preflight.sh`. It checks the host (Linux, Docker >= 20.10: older versions can publish a `127.0.0.1:` port on every interface in some
setups), loopback-only publishing, that the edge gateway IS `PORTICO_TRUSTED_PROXY`, that the per-client limiter acts through the proxy, that an UNTRUSTED source's claimed `X-Forwarded-For` is ignored (the
red: one shared budget), that the proxy overwrites the forwarded headers, and that the proxy has no admin API (`admin off`). It ends `PILOT PREFLIGHT: PASS` or `FAIL`, and a check it could not run prints
`NOT MEASURED` and counts as a FAIL. **Do not take real traffic until it prints PASS on the pilot VM.** (On the macOS laptop it prints FAIL with the Linux checks NOT MEASURED: that is the correct answer there.)

## Runbook: uploads stranded as `skipped` (until W2.9)

Until W2.9 lands, a clamd outage longer than about 65 seconds can leave an upload as `skipped`: each failed scan spends an attempt, and after five the document is given up on and stays unreleased after clamd
returns (never served: fail closed holds, it just does not recover). **The proofs state the limit they measured: the normal `clamd-down` run is an outage of about 60 s and PASSes; the long run (about
150 s, `t1-clamd-down-long`, `t4-clamd-down-long`) is an EXPECTED-FAIL gate** until W2.9; when W2.9's sha is given, `PROOF_W29=<sha> deploy/proof/run-all.sh` re-runs both at that tip and they must PASS.
Monitor: `select count(*), min(created_at) from submission_document where scan_status = 'skipped';` should be 0; alert when it is not. To put stranded rows back (after clamd is healthy again, and only for
rows whose file you have confirmed is intact), as the database superuser: `update submission_document set scan_status = 'pending' where scan_status = 'skipped';` and let the scanner pick them up; check the
audit rows for each. Do not set a row to `clean` by hand: only the scanner's verdict does that.

`up --wait` returns only when `db` and `clamd` are healthy, `migrate` has exited 0 and `app` is healthy. **The first start after a fresh signature download is SLOW, and the operator should expect it** (measured: more than four minutes on a laptop, so the scanner's `start_period` is 900 s and `up --wait` / `restore.sh`
wait up to 1200 s): clamd starts from the signature database baked into the image (weeks old) and the health check calls a database older than its limit unhealthy, so the scanner (and with it the app, which waits for
it) is not healthy until freshclam has fetched the current database and clamd has loaded it (`SelfCheck 60`). During that window `docker compose ps` shows `starting`, not a failure. Always `--build` before a manual `docker compose run migrate`: a stale `migrate` image is an old script.

## The proxy hop (TLS, forwarded headers, trusted proxies)

**TLS is not in the Compose stack.** The app listens on plain HTTP on `127.0.0.1:${PORTICO_PORT}` and a TLS proxy ON THE VM forwards to it. `proxy/Caddyfile` is the reference
(Caddy 2) and says in its header what it needs: a **wildcard certificate** for `*.<base domain>` supplied by file (a wildcard cannot be issued over the HTTP challenge: use your DNS
provider's tooling and reload Caddy after a renewal), HSTS on every response, TLS 1.2 and 1.3 only, a permanent redirect from port 80, a **56 MiB body cap** (the public form's post limit)
and a body timeout **equal to `INTAKE_BODY_DEADLINE_SECONDS`** (set `PORTICO_BODY_SECONDS` to the same number: the proxy cuts a slow body when the app would).

**The proxy must OVERWRITE inbound `X-Forwarded-*` headers, never append.** The app believes `X-Forwarded-For` from the proxies named in `Http__TrustedProxies__<n>` and from nothing
else. The reference sets `X-Forwarded-For`, `-Proto` and `-Host` from the connection itself and removes `Forwarded`. Any other proxy you use must do the same.

**Any other proxy must set `X-Forwarded-Proto` too, by overwriting or appending, never by leaving the client's value.** Caddy does it itself (and the reference keeps its explicit
`header_up X-Forwarded-Proto {scheme}`, which overwrites). For nginx: `proxy_set_header X-Forwarded-For $remote_addr; proxy_set_header X-Forwarded-Proto $scheme; proxy_set_header X-Forwarded-Host $host;`
(`$remote_addr`, not `$proxy_add_x_forwarded_for`, which appends to what a client sent).

**Static assets and the per-client concurrency cap.** The shared stylesheets and scripts are served at `/assets/portico.css|js` and `/assets/staff.css|js` on main (checked in `Web/WebServices.cs` and
`Web/StaffUi.cs`), **not under `/staff` or `/account`**, so they do not share the cap that guards those paths. The W1.1e.2 tree has no `/assets` routes at all (it predates them), so this was not
re-checked there: re-check when the two meet.

**Upload budgets behind the proxy: not proved yet.** W1.1e.2 adds a per-client upload limit keyed on the client address. With `Http:TrustedProxies` wrong or empty every registrant would share
one budget (an outage); `proof/prove.sh proxy` shows the mechanism for the sign-in limiter on W1.1e (two clients through the proxy get separate budgets; an untrusted proxy shares one), but the
upload budget itself needs the W1.1e.2 tree (7th upload from client A is 429, client B still succeeds) and is open.

**The trusted proxy is pinned.** `compose.yaml` gives the `edge` network a fixed subnet (172.28.0.0/24, gateway 172.28.0.1). A proxy on the VM reaches the published port, and the app
sees the bridge gateway, so `PORTICO_TRUSTED_PROXY=172.28.0.1` (required in `deploy/.env`) names exactly that and nothing wider. If the subnet clashes with another on the VM change
`PORTICO_EDGE_SUBNET`, `PORTICO_EDGE_GATEWAY` and `PORTICO_TRUSTED_PROXY` together. Why it matters: without it every client shares the proxy's address and the per-client limits become
one budget for everyone (gap 18); with a wildcard anyone could pick their own address. `deploy/proof/check-config.sh` fails the build if a proxied stack has the list empty or too wide.
The setting is read by the W1.1e build (`Http:TrustedProxies`); an older build ignores it and is unsafe behind a proxy.

**Gap 24 is visible, on purpose.** Behind a TLS proxy the app sees plain HTTP. **Measured** (`prove.sh proxy-form`): the trees that predate the W1.1e line (main, W2.2, W1.1c, W2.4) answer **500
on every form page** behind the plain-HTTP proxy ("AntiforgeryOptions.Cookie.SecurePolicy = Always, but the current request is not an SSL request"), so they are served with TLS of their own in
the proofs (`compose.proof-direct-tls.yaml`) and **cannot be deployed behind this proxy yet**. **The W1.1e tree is NOT shown to serve a form page behind the proxy**: on it `proxy-form` found
no public form page (the probed pages answer 404), so it prints `PROXY FORM: NOT MEASURED`, which is not a pass. All that was shown on W1.1e is that the sign-in limiter's per-client key follows
X-Forwarded-For from the trusted proxy (`proxy`), and that a same-origin write to `/api/staff/**` is not refused as cross-origin (401, an unauthenticated answer). Whether the forms work behind
the proxy is W1.1e.2's to close, and the supervisor's integration condition I3 (the combined tree behind this proxy) is the proof; it is not done here.

## What the stack guarantees

- **One app instance.** The invitation throttle is in memory, so N instances multiply its limits (gap 9a). Scale up, not out, until that moves to the database.
- **Hardening.** App: user 10001, `read_only: true` (writes only `/tmp`, a tmpfs mounted `noexec,nosuid`, and the three volumes), `cap_drop: ALL`, `no-new-privileges`. `db`, `clamd` and
  `migrate`: `cap_drop: ALL` and `no-new-privileges`; `db` and `clamd` add back only CHOWN, DAC_OVERRIDE, FOWNER, SETGID, SETUID (what their entrypoints take to fix ownership and drop to
  their own user), `migrate` adds nothing. `proof/prove.sh up` shows every one of these from the RUNNING containers.
- **Segmentation.** `dbnet` is `internal: true` (no route out) and holds app, db and migrate; Postgres is on no other network. `scannet` holds app and clamd (not internal: clamd must
  reach the signature mirrors). `edge` holds the app alone. With the scanner overlay the scanner replaces the app on `scannet`.
- **Resource limits.** `mem_limit` (= `memswap_limit`: no swap, so a runaway is killed, not slowed): db 2g, clamd 3g, app 1g, migrate 256m, scanner 512m; `pids_limit` on every service;
  `oom_score_adj`: clamd +500 (the first victim: it restarts and the app fails closed while it is gone), app 0, db -500. Every service logs with json-file, 10 MB x 5.
  Override with `DB_MEM_LIMIT`, `CLAMD_MEM_LIMIT`, `APP_MEM_LIMIT`. The numbers are starting points: measure under your own load before the pilot.
- **`init: true` on the app, and why.** As PID 1 the .NET runtime ignores the abort signal an unhandled start-up exception raises: a refusing app spun at 100% CPU, stayed "running"
  and served nothing. With an init process the container exits 134, `restart: unless-stopped` retries, and a bad configuration is visible. `prove.sh up` asserts `HostConfig.Init` on the
  running container; `refuse-no-init` is the red record.
- **Fail-closed scanning.** The app is unhealthy until clamd answers a PING; a download of a file that is not `clean` is refused. With clamd stopped BEFORE an upload, the file stays
  `pending`, every probe across the down window is refused with 403, and it becomes `clean` and downloadable once clamd is back (`clamd-down`).
- **Scanning refuses what it cannot read.** `clamd.conf` sets `AlertEncrypted yes`: without it clamd answers `OK` for a password-protected PDF (proved by W2 against clamd 1.5.4) and
  the scanner would release it. `check-scanner.sh` sends an encrypted PDF through the running clamd and exits 1 unless it answers FOUND; it also reads the file, so a clamd that was not
  restarted after the file changed fails too.
- **Signature freshness is an ALARM, not a control.** The scanner's health check reads the build date clamd reports for its newest database (`VERSION`) and turns the container `unhealthy` past
  `PORTICO_SIGNATURE_MAX_AGE_HOURS` (default 72), or when the date cannot be read (`PORTICO_SIGNATURE_STALE=fail`, default; `warn` only prints). **It does not stop the scanner from marking a file
  clean against old signatures**: an unhealthy container keeps running and keeps scanning. Making the scanner refuse to mark clean while its signatures are stale is an application change
  (routed to W2); until then the protection is that someone is told. **Wire it:** alert when `docker inspect -f '{{.State.Health.Status}}' <project>-scanner-1` is `unhealthy` for more than
  15 minutes (any monitor that can run that command, or read the Docker events stream, will do), and read `docker logs <project>-clamd-1` for freshclam errors (clamd and freshclam both log to
  stdout). **The owner sets both numbers.**
- **Three logins, three passwords.** `portico_app`, `portico_auth` (after migration 010), `portico_scanner` (after 011). The migration job refuses a placeholder, a password shorter than 16
  characters or a repeated one **for the superuser (`PGPASSWORD`) too**, and fails if any `portico_%` role has SUPERUSER or BYPASSRLS. Role passwords reach psql through `\getenv`, never
  on a command line. The migrations run as the real `postgres` superuser.
- **The dedicated scanner (gap 21c) is the DEFAULT, in `compose.yaml` itself.** The build must have W2.4's `--role scanner` (a tree without it can only be proved with the legacy overlay, which `check-config.sh`
  refuses as a production combination; `check-config.sh` also fails any production combination in which the web app holds `ConnectionStrings__Scanner` or `Scanner__Clamd__Endpoint` or is on `scannet`,
  with a mutant for each). `backup.sh`, `restore.sh`, `check-scanner.sh` and the Quick Start need no overlay flag. The scanner is its own container (so its own PID
  namespace and user: a compromise of the web process cannot read `/proc/<scanner>/environ`), takes `--role scanner` as its only argument and holds the
  scanner connection string and clamd's address. The web service gets neither (the web process refuses to start with the scanner credential). The scanner serves no HTTP: it is supervised
  by Compose (`restart: unless-stopped`), its health check is clamd's, and you should alert when its `Scan pass N finished` log line stops appearing. It waits for a HEALTHY clamd, and at
  start-up it runs W2.8's canary: it sends a generated password-protected PDF to clamd and **exits 1 unless clamd calls it encrypted** (so a clamd without `AlertEncrypted yes` or
  `ScanPDF yes` keeps the scanner down, visibly, instead of releasing files it never read: `prove.sh scanner-canary` shows green, red and green again). The attachments volume is mounted
  READ-WRITE for the scanner because the build's start-up check of the attachments root writes a probe file there (read-only killed the scanner: measured); W2 can remove that write.

## Configuration, and whether the app refuses to start without it

Outside Development the app must refuse to start when a required value is missing. Proved per key by `prove.sh refuse`: the container is started with that one variable removed. Each
tier PINS the keys it does not use (they must NOT refuse, so a tree that starts using one is noticed). Logs `t*-refuse.txt`.

| Setting (compose env) | From | Refuses when missing? |
|---|---|---|
| `ConnectionStrings:App` | `POSTGRES_DB`, `PORTICO_APP_PASSWORD`, pool | yes |
| `ConnectionStrings:Auth` | `PORTICO_AUTH_PASSWORD`, pool | yes (W1.1c) |
| `ConnectionStrings:Scanner` | `PORTICO_SCANNER_PASSWORD`, pool | web: must NOT be set with the scanner overlay; scanner: see `scanner-separation` |
| `DataProtection:KeysPath` | `keys` volume `/data/keys` | yes |
| `Public:BaseUrlTemplate` | `https://{tenant}.${PORTICO_BASE_DOMAIN}` | yes (W1.1c) |
| `Mail:OutboxPath` | `outbox` volume | yes (W1.1c) |
| `Attachments:RootPath` | `attachments` volume | yes (W2.2) |
| `Attachments:IpHashKey` | `ATTACHMENTS_IP_HASH_KEY` (32+ chars) | yes (W2.2) |
| `Scanner:Clamd:Endpoint` | `tcp://clamd:3310` | **NO.** W2.2 defaults to `tcp://127.0.0.1:3310`. The deployment still fails closed: the app's health check pings clamd. |
| `Intake:BodyDeadlineSeconds` | `INTAKE_BODY_DEADLINE_SECONDS` | **NO.** The app defaults to 300 s. Compose requires the variable; the app would not notice. |
| `Http:TrustedProxies:0` | `PORTICO_TRUSTED_PROXY` | Compose requires it; `check-config.sh` fails a proxied stack without it. The app (W1.1e) refuses an empty entry or a wildcard. |

## The seed

`PORTICO_SEED_FILES` is set only by the proof overlay, and the migrate image carries no seed files: a production stack cannot seed. `check-config.sh` fails a combination without the proof
overlay that sets it. When it is set, `migrate.sh` seeds ONLY a database with no tenant, in ONE transaction, so a seed that fails half way leaves nothing (`prove.sh seed-once`: red with the
guard removed, green with it, and the half-failing seed).

## Connection pools (gap 22): a CONFIGURATION budget

Postgres runs with `max_connections=100` and `idle_in_transaction_session_timeout=6min`. **`prove.sh pool-budget` checks the arithmetic of the configured caps against the running database. It
applies no load and is not evidence that the pools are big enough for any traffic.**

| | pool | |
|---|---|---|
| App (`portico_app`) | 30 | each in-flight upload pins one for the whole body, up to the body deadline |
| Auth (`portico_auth`) | 10 | |
| Scanner (`portico_scanner`) | 4 | |
| **pools** | **44** | |
| reserve | 20 | `superuser_reserved_connections` 3, the migration job, `pg_dump`, an operator's `psql`, monitoring |
| limit | 80 | `max_connections` - reserve |

The rule: **App + Auth + Scanner <= max_connections - 20.** Change the numbers in `deploy/.env` and re-run `pool-budget`.

## Backups

```
export PORTICO_BACKUP_RECIPIENTS=/etc/portico/backup-recipients.txt     # age PUBLIC keys, holder 1
export PORTICO_KEYRING_RECIPIENTS=/etc/portico/keyring-recipients.txt   # age PUBLIC keys, holder 2 (must differ: backup.sh refuses a shared recipient)
deploy/backup.sh /var/backups/portico/2026-11-27       # a new directory, mode 700; safe on a running stack; needs `apt install age`
```

**Nothing leaves the VM unencrypted, and the keys to open it are not on the VM.** The output directory holds exactly two files:

- `data.tar.age`: one tar stream with the database dump, the role definitions (no passwords), the attachments and the outbox, `manifest.txt` and `SHA256SUMS` (the checksums are inside the encryption).
- `keyring.tar.age`: the data-protection key ring, a separate artefact for a DIFFERENT recipient. Whoever can read the data cannot, by that alone, read what the key ring protects (staff TOTP
  secrets, session cookies), and the reverse. It must still be restored with the database: both are needed.

**Hold the identities (private keys) off the VM**, with two different people or devices (a hardware token, a password manager of the owner, a sealed envelope). Only the recipient files
(public keys) are on the VM. Back up the identities too (losing both makes the backups useless; losing one makes them useless without it).

What the encryption does and does not do. A file does not open without the right identity, and a changed byte makes the file refuse (`age` authenticates every chunk). **It does not say who
made a file:** anyone with the public recipient file can make a valid archive. Keep the recipient files as private as the identities if that is in your threat model, and compare the sha256 of
the two `.age` files where they arrive with the values `backup.sh` printed on the VM.

**The exports-root marker (W5.4).** The export store writes `exports/.portico-exports-root` into the data volume when it creates `exports/`, and its retention sweep refuses a directory without
it (so an unmounted volume is never read as "nothing to keep"). Mount the data volume at the attachments/data ROOT, never at `exports/` itself; if a deployment must mount at `exports/`, put the
marker there once (`docker compose exec app touch /data/attachments/exports/.portico-exports-root`). The marker is an ordinary file in the attachments volume, so `backup.sh` carries it
(the manifest says whether it was there) and `restore.sh` checks it came back (`exports root marker: present in the backup and present after the restore`, else DIFFER).

The manifest records the schema md5, the exact row count of every public table AT THE DUMP'S SNAPSHOT (one repeatable-read transaction: `pg_dump --snapshot` and the counts read the same
snapshot, so a live app cannot make them disagree) and the sha256 of every file read from the attachments ARCHIVE, not from the live volume.

```
export PORTICO_BACKUP_IDENTITY=/secure/data.key PORTICO_KEYRING_IDENTITY=/secure/keyring.key       # brought for the restore, taken away after
deploy/restore.sh --expect-sha256 /secure/records/2026-11-27.sha256 /var/backups/portico/2026-11-27   # into a FRESH stack; exit 0 only when everything verifies
deploy/restore.sh --force-volumes --expect-sha256 ... ...                                              # empties the three FILE volumes first (never the database)
```

**A forged archive is refused because you pinned the hashes, not because age signs.** age proves a file was not changed after it was made; it does not say who made it, and the public recipient that
makes a valid archive is on the VM. So someone who can write the backup store could make a self-consistent archive (altered payload, regenerated checksums, encrypted to the recipient) that passes
every internal check, and `restore.sh` runs `globals.sql` and `db.dump` as the database superuser. We chose **pinned hashes over signatures** (decision: one fewer tool and key pair to run offline, and
the operator already copies two hash lines; the cost is one record per backup). `backup.sh` prints the sha256 of `data.tar.age` and `keyring.tar.age` when it finishes: **copy those two lines
off the VM, into a place the backup store's writers cannot reach, the same day.** `restore.sh` refuses to start without `--expect-sha256 <that record>` (exit 64), compares both files BEFORE it
decrypts anything, and exits 1 on a mismatch ("does NOT match the operator's record"). Behind that, it also refuses, whole and before any database or volume is touched: a `globals.sql` with any line outside
`deploy/restore-globals.allow` (only comments, SET lines, `CREATE ROLE`, `ALTER ROLE ... WITH` the NO-forms of SUPERUSER, CREATEROLE, CREATEDB, REPLICATION and BYPASSRLS plus LOGIN/INHERIT, role
settings and GRANTs: a psql metacommand or a role made superuser is refused), and an archive that holds a symlink or any member that is not a regular file or directory. After the post-migrate
verification fails, it stops the app. **The recipient files are sensitive**: whoever can change them can decide who can read every future backup, so keep them as private as the identities.
Staging for the plaintext is `/dev/shm` when it has room. `deploy/proof/prove.sh backup-restore` shows the consistent forgery refused by the record, no record refused, and forged globals, a superuser
grant and a symlink refused by the allow-list and the member check, plus the three `backup.sh` refusals (shared recipient, a private key in a recipient file, an existing output directory: each exit 64
and named).

`restore.sh` first checks, before any volume or database is written, that **every file in `attachments.tgz` hashes to its line in the manifest: zero-byte files and the exports-root marker included, nothing skipped**. A changed
document hash, a changed marker hash and a DELETED marker each say `attachments DIFFER` and stop (`prove.sh backup-restore` shows all three; the red record of the round before this check, where a forged document
hash was not refused, is `artifacts/w6/deploy-1/round1/t1-backup-restore-att-red-b76a2cf8.txt`).
`restore.sh` decrypts first and refuses, before it changes anything: a file that does not decrypt, unexpected members, a checksum mismatch, a database with tables (it never drops), a target
volume that is not empty (it names the volume and the flag). It then restores, and **compares the schema md5 and every row count straight after `pg_restore`, BEFORE the migration job runs**
(a migration must not be able to repair a wrong restore unseen): on `DIFFER` it stops there with the app not started. After migrate and the app it verifies again, plus the attachment
checksums and the key ring's owner and mode. Extraction uses `--no-same-owner --no-same-permissions` and then makes the files the app's (10001, 700/600): nothing in an archive chooses an
owner or a mode. **Test a restore into a scratch stack after the first backup and then on a schedule: a backup that has not been restored is a hope.**

Backups written by `backup.sh` as a normal user are owned by that user: the volumes are copied by `tar` to a pipe, never by a root container writing into a bind mount. (Run on a Linux host this
has NOT been tested; the proofs ran on macOS with Docker Desktop.)

## Updating a pin

Images are pinned by digest: `postgres`, `clamav/clamav-debian`, `dotnet/sdk`, `dotnet/aspnet` (and `caddy` in the proof overlay). To move one: `docker pull <image>:<tag>`, read the digest
(`docker images --digests`), edit the `@sha256:` in `compose.yaml` or `Dockerfile` (and `PORTICO_HELPER_IMAGE`'s default in `backup.sh` and `restore.sh` for postgres), run
`deploy/proof/prove.sh config` and the proofs, and commit the change on its own. Do it on a schedule: a pin that is never moved is a CVE that is never fixed. A **chiseled** aspnet image
with a compiled health probe (no shell, no curl) would shrink the runtime further; it needs a probe from the app and is not done.

## Monitoring (what to watch; no vendor)

Alert on these, from the VM, with whatever you run:

1. **App health.** `docker inspect -f '{{.State.Health.Status}}' portico-app-1` is `healthy`; restarts (`.RestartCount`) not climbing. The check sends a tenant Host, needs clamd to answer,
   and is unhealthy when clamd's signatures are older than the limit.
2. **ClamAV signatures and freshclam.** `docker logs portico-clamd-1` for freshclam errors (it logs to stdout); the health check already reports the age.
3. **The scanner** (when the overlay is used): a `Scan pass N finished` line every `Scanner:Worker:IntervalSeconds`; silence is the alarm.
4. **Scan backlog.** `select scan_status, count(*) from submission_document group by 1;` : `pending` that does not fall, and any `infected`.
5. **Connections.** `select usename, count(*) from pg_stat_activity group by 1;` against `max_connections` (100): alert at 70; any `idle in transaction` older than a minute.
6. **Disk.** `pgdata`, `attachments` and the backup directory; alert at 80%. Container logs are rotated (10 MB x 5 each).
7. **Backups.** Age of the last backup (26 h for a daily one) and of the last test restore (35 days); the sha256 of the `.age` files where they arrive.
8. **Errors.** `docker logs portico-app-1` for unhandled exceptions; the audit log for repeated failed sign-ins or `document.scan_failed`.
9. **The proxy's certificate expiry** (outside this stack), and `deploy/check-scanner.sh` after every deploy.

## Running the proofs

```
deploy/proof/run-tier.sh t0 config up migrate-twice migrate-checks seed-once pool-budget refuse refuse-no-init signatures proxy-config scanner-check
deploy/proof/run-tier.sh t1 up provision clamd-down seed-doc backup-restore restore-safety restored-download specs
deploy/proof/run-tier.sh t3 up proxy-form proxy          # w1.1e: Http:TrustedProxies, served THROUGH the reference proxy
deploy/proof/run-tier.sh t4 up provision scanner-separation scanner-canary clamd-down    # w2.4-scanner, with the scanner overlay
PROOF_PROXIED=1 deploy/proof/run-tier.sh t1 up proxy-form   # gap 24: the older trees behind the plain-HTTP proxy (500 on every form page)
```
`t0`, `t1`, `t2` and `t4` are served with TLS of their own (see "Gap 24"); only `t3` goes through the proxy. `scanner-check` runs `check-scanner.sh` against two throwaway clamd containers:
exit 1 with `AlertEncrypted no` in the file or in the running daemon, 0 with it on, 64 with no clamd to ask.

Each tier is `git archive <ref>` plus this directory's `deploy/` (`proof/make-tree.sh`); every log names its tree, the archive's sha256, the deploy commit and the time, and every proof's exit code
is read from its own `PASS`/`FAIL` verdict lines. A tree is built for testing only: nothing is merged. The specs and the ledger run from this checkout's `tests/`, whose tree id is printed
beside main's. They need Docker and Node; the served ledger run needs the tests' `npm ci`. `compose.proof.yaml` is never part of a deployment.
