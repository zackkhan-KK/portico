# W6 deploy-1 round 2 (27 Nov, w6/deploy-1.2 d207f805; answers W6-deploy-1-round1.md)

| Reviewer | Verdict |
| --- | --- |
| sme-security | **APPROVE**, narrow. The four blockers hold: there is no bypass of backup separation, no spoofable client key, no way to serve an unscanned file while clamd is down, and no restore that cannot fail. Items 1, 2 and 4 must be fixed or relabelled. |
| sme-qa | **REJECT**, narrow. Blocker 3 is solidly proven. Blocker 1 is only half asserted. Blocker 4 is proven only for outages of about a minute or less. Blocker 2 has no run on the production proxy path and no combined tree. |
| **supervisor** | Under ruling 11(c) there is no round 3: the remaining work is **re-cut as deploy-1.3**, the list below. deploy-1 is a pilot gate, not a demo gate. |

Proven:
- **Clean evidence.** Every log carries its stamp first, then the ref, sha and archive sha256. The tree-cache key is correct, and the change from the stamp to the head is only README text and one match string.
- **Secrets and exposure.** No secret on argv (`\getenv`). No docker.sock mount. No `.env` in the build context. The app port is published only on 127.0.0.1, nothing is published for the db, and `dbnet` is internal. The web service holds no scanner credential (checked in `/proc/1/environ`).
- **Proxy headers.** Caddy overwrites X-Forwarded-For, -Proto and -Host and strips Forwarded. The red with a wrong trusted proxy is a real red.
- **Restore.** The restore reds are real (rows, md5 and attachments each say DIFFER and exit 1), and the green verifies before migrate.
- **check-scanner.sh** has real reds (1 for "the file says no", 1 for "the daemon says no", 64 when there is nothing to ask). The scanner canary's red names its reason.

## deploy-1.3 (W6; new commits; red first; an evidence-only head; logs from the committed driver)
1. **Signed or pinned backups** (security 1, medium). A self-consistent forged archive passes every check today, and restore runs `globals.sql` and `db.dump` as superuser.
   - Verify a signature with an offline key (minisign or `ssh-keygen -Y`) before decrypting, OR require `--expect-sha256` from the operator's own record. Pick one and say why.
   - `globals.sql` is generated and checked against an allow-list (CREATE/ALTER ROLE only); any other line, psql metacommands included, is refused.
   - The README says the recipient files are sensitive.
   - Red: a CONSISTENT forgery (payload altered, checksums regenerated, re-encrypted to the recipient) is refused.
2. **The separated scanner is the default** (security 2, medium).
   - Fold the overlay into the base file, or make it part of the Quick Start, backup, restore and check-scanner.
   - New check-config rules: in every production combination the app has no `ConnectionStrings__Scanner` and is not on `scannet`. Add a mutant per rule.
3. **The clamd-down limit is stated, and the long run is a gate** (QA 1; security 3). Until W2.9 lands:
   - the README states the limit (an outage longer than about 65 s strands uploads as `skipped`), with a runbook: a monitoring query on `skipped`, and the SQL to put those rows back to `pending`;
   - the verdict text says "outage ≤ N s";
   - `t4-clamd-down-long` (`PROOF_DOWN_PROBES=30`) is committed as an expected-FAIL gate.

   When I send you W2.9's approved sha, re-run t1/t4 normal and long at that tip: the long run must then PASS.
4. **The production proxy path** (QA 2; security 6).
   - Add a proof with Caddy on the HOST network in front of `127.0.0.1:APPPORT`, trusting ONLY the gateway, plus a red that removes that trust (one shared key).
   - Add `admin off` to the Caddyfile.
   - State a minimum Docker version (loopback publishing).
   - Linux: if you cannot run a Linux host, make this proof a **pilot runbook step** (`deploy/proof/pilot-preflight.sh`) that the operator runs on the pilot VM before go-live, with a PASS/FAIL output. Say so in the README.
5. **No vacuous PASS** (QA 3). PROXY FORM requires 200 on a page that exists, and prints NOT MEASURED on a 404 (which is not a PASS). Correct the README's w1.1e claim.

   The combined tree (w1.1e.2 plus w2.4-scanner behind Caddy) cannot be built without a merge, so it is **integration condition I3, run by the supervisor**. Do NOT combine branches.
6. **Assert the backup claims** (QA 4).
   - The directory listing is exactly the two `.age` names, each file is mode 600 and the directory 700, and there is no SHA256SUMS outside.
   - Reds for a shared recipient, a private key in a recipient file, and an existing output directory: each must exit 64 and name its reason.
7. **Signature freshness is relabelled** (security 4). The README calls it an alarm, not "fail closed", and gives the alert wiring. Making the scanner refuse to mark files clean against stale signatures is an app change, routed to W2.
8. **Privacy.** Scrub the local username from every committed log (`t1-backup-restore.txt` holds an `ls -l` owner). `sanitise` must rewrite owner and group names. Grep every log under `artifacts/w6/` for the local user and host names before committing.
9. **Reproducibility** (QA 11, 10).
   - Commit the driver as `deploy/proof/run-all.sh`.
   - run-tier pins tiers by sha (an env var), never by a moving branch name, and so does migrate-checks' red.
   - The README step list includes the ledger, the long run, the dotnet SDK and `npm ci`.
   - Every step asserts a clean tree for `deploy/` and `tests/`.
   - Label images with the archive sha, and check the label before use.
   - Stamp the manifest copy.
10. **Precise negatives** (QA 8, 9).
    - clamd-down probes assert `document_not_released`; migrate-checks assert the reason text.
    - The XFF overwrite check compares against the real client IP; "B served" means 200 (not "not 429").
    - Add a positive control for TLS 1.0; the slow-body check asserts the 408.
    - One config mutant per check-config rule, each asserting its rule name; a trusted-proxy CIDR wider than /32 is refused.
11. **Cheap hardening** (security 8, 9, 12).
    - migrate runs with `--rm`, or is removed after `up`.
    - Restore checks that every member is a regular file (`tar -tvf`), rejects symlinks in `attachments.tgz`, and stops the app on a failed post-migrate verification.
    - Backup staging goes to `/dev/shm` when it is big enough.
    - `.dockerignore` adds `deploy/backups/`.
    - check-config asserts the app port is bound to 127.0.0.1 only and that `edge` holds only the app.

## Routed elsewhere
- **W2 (in W2.9 now):** an infrastructure failure spends no attempt (security 3, QA 1); the scanner probe write (security 10c); the archive canary, and re-running it after a clamd restart (security 7).
- **W2, later:** the scanner refuses to mark clean while signatures are older than the limit (security 4, the app half).

## Follow-ups (deploy-2, after the pilot gate)
- Restore-safety assertions through restore.sh itself (QA 5).
- Unique padding per upload, plus a document-to-sha mapping and a payload-corruption red (QA 6).
- `refuse` on t1 and t4, with the TLS env fixed (QA 7).
- Egress limits (security 5).
- Secrets as files (security 8).
- `db`, `clamd` and `migrate` as non-root, read-only (security 12).
- OOM and pid limits proved under load.
