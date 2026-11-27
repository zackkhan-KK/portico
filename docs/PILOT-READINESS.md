# Pilot readiness: 26 Nov

**Verdict: not ready for a client pilot.** The foundation is sound and proven, but there is no product a
client could use yet. The 8 Dec demo is at risk: it is achievable only if the work below runs in parallel
from today and the four owner decisions at the end are made this week.

Every figure below was measured on `main` and is backed by `artifacts/`.

## What exists and is proven

| Area | State |
| --- | --- |
| Database | 7 migrations, re-runnable. RLS on every tenant table. Audit is append-only. 70/70 across 5 suites. |
| Control coverage | Mutation gate: 50 mutants on main, 17 killed. W7 brings it to 29 killed; 008 removes the 11 inert. |
| Staff auth API | Login and MFA with lockout, serialised per account (proven red without the lock). Audit on every attempt. 52/52 .NET tests. |
| Test harness | Six flow specs, an axe gate proven to block, a role x endpoint matrix, and an 8,000-record seed. |

## What a pilot needs that does not exist

| # | Gap | Pilot impact | Owner | Status |
| --- | --- | --- | --- | --- |
| 1 | **User interface partly built.** On main (27 Nov, 160d917): the public form (W2.1) and the staff review console (W4.2: queue, form filter, decisions with audit, document download behind the scan gate). Not yet on main: attachments (W2.2), the business portal (W3.1), export (W5). | Blocking | W2, W4, W3 | Flows 3 and 4 pass on a served CI-equivalent run (`artifacts/supervisor/w42r3b-served-2`) |
| 2 | **3 of 18 contracted API operations implemented** (staff login, MFA verify, business list). | Blocking | W1-W5 | In sequence |
| 3 | **No business login or sessions.** `app_session` exists, but no endpoint creates one. Flow 2 (claim) is impossible. | Blocking | W1.1b | Next, after 008 |
| 4 | **Public intake:** no form rendering from `form_definition`, no upload storage, no submission UI (flow 1). | Blocking | W2 | Dispatched |
| 5 | **Staff queue:** no submission list, detail or decision endpoints, and no UI (flow 3). | Blocking | W4 | Dispatched |
| 6 | **Export** (flow 5): an endpoint stub only, with no job runner and no download. | Blocking | W5 | After W3 |
| 7 | **Screen-reader flow** (flow 6) does not exist as a test. | Blocking | W6 | Queued |
| 8 | **The API contract is not frozen:** no request or response schemas, no error-code enum, no per-operation statuses. | High | W1 (auth), then per slice | Per slice |
| 9 | **No deployment.** Hosting is decided by owner ruling 1 (26 Nov): one Linux VM running Docker Compose, with the app, a self-managed Postgres 16 whose migrations run as the real `postgres` superuser, a mounted attachments volume, and the ClamAV sidecar. Still to build: the container image, the Compose file, environment config, backups we run, and monitoring. **Deployment constraints from W1.1c (27 Nov):** (a) one app instance only, because the invitation throttle is in memory, so N instances multiply its limits; a shared store is needed before a second instance; (b) pools of app 40 and auth 20 total 60 of Postgres' default 100 connections, so a second instance needs smaller pools; (c) `Public:BaseUrlTemplate` needs a base domain of two or more labels, and a load-balancer health check that sends a bare or single-label Host gets 400 `invalid_host`, so it must send a tenant Host; (d) `Mail:OutboxPath` must be set in Production, on a directory the service owns. | Blocking for a pilot, not the demo | W6 (deployment slice, not yet scheduled) | Decided, not built |
| 10 | **CI covers the DB and API layers only.** CI runs on every push to `main` and independently reproduces the database layer (9 suites, 468/468) and the API layer (148/148) on a clean runner. The six demo flows and the authz matrix are **not** exercised in CI: the `app` job serves no application, so all 185 of its specs skip. The gap stays open until CI starts the app and ruling 9's ledger applies. | High | W6 (rulings 4, 5, 9) | Narrowed (owner ruling 10). No longer an owner escalation |
| 11 | **Malware scanning not wired.** Storage is the mounted volume, and scanning is a ClamAV sidecar reached over clamd `INSTREAM` (owner ruling 2). Migration 011 adds the audited `set_document_scan_status` transition (ruling 8). Fail-closed: anything but an explicit clean verdict leaves the file `pending`, with download blocked. | Blocking for a pilot | W2 (011 + scanner client) | Decided (ruling 2). Escalation closed |
| 12 | **The 8,000-record migration** has a generator for synthetic data only. The client's real data path and claim invitations (mail) are not built. | Blocking for a pilot | W3, W5 | Later |
| 13 | **Rate limiting and lock-timeout auditing.** Login is DoS-able by one email address; this is known and deferred. | High before public exposure | W1.1b | Next |
| 15 | **A business can approve its own registration** and rewrite or delete its documents, including setting `scan_status='clean'`, with no audit row. `submission_access` and `submission_document_access` (002) are `FOR ALL` with a business branch. Found by sme-security on 26 Nov, and verified unchanged since 002. | Blocking (authorization, non-negotiable) | W7 round 2 (migration 009) | **Closed**: 009 merged in 3968915 and reproduced (write_split_009 77/77) |
| 16 | **No manual screen-reader pass.** Flow 6 is automated with axe and focus assertions only. Real NVDA and JAWS (on Windows) and VoiceOver (macOS and iOS) need a person. iOS may not announce the error summary after a failed submit. | High for flow 6. Proposal §10's conformance report cannot be issued without it (DESIGN-DIRECTION §6). | **Waseem Khan** (owner ruling 3; needs a Windows machine for NVDA and the JAWS demo mode). The recorded write-up is a deliverable for proposal §10. About 18 h: a keyboard-only pass of the six flows (3 h); a screen-reader pass with NVDA+Firefox, JAWS+Chrome, VoiceOver macOS Safari and VoiceOver iOS Safari across the six flows (12 h); and a recorded write-up (3 h). Session 1 covers flows 1, 3, 4 and 6 after W2.1 and W4.2 merge. Session 2 covers flows 2 and 5 after W3 and W5. | Assigned. Escalation 1.2 closed |
| 17 | **Row-level security trusts identity that the app sets.** Since 002, `portico_app` sets `app.tenant_id`, `app.actor_type`, `app.staff_id` and `app.account_id` itself. RLS stops missing-filter bugs and cross-tenant mistakes. It does NOT stop a SQL injection on the app connection from acting as any staff member in a tenant. W1.1b moves session minting and claim-link issue to a separate `portico_auth` role. **That alone does not stop injection creating a login.** Found by sme-security, 27 Nov: `portico_app` still has insert, update and delete on `staff_user` (from 002), including `password_hash`, `mfa_secret` and `role`. An injection can reset an admin's credentials and then sign in normally. W1.1b round 3 revokes those writes. Other stated residuals: (1) the API process holds both connection strings, so code execution in the API bypasses the split; (2) `record_auth_event` lets the app forge some 'system' audit rows; (3) an attacker who knows a staff email can keep that account locked out by failing its login, without ever knowing the password. (4) Exports (W5.1, 27 Nov): `export_request` and `export_download_open` check staff_admin through the same identity settings, so an injection can queue a full export for any tenant and open a recently completed one. It cannot write `export_job` or read `storage_key` directly. The wider gap needs signed session context, which is a design change after the demo. Found 27 Nov (sme-security, sme-database). **Operating rule, 27 Nov (supervisor-decisions-2026-11-27.md #4): NOT accepted.** The demo and every pre-pilot environment hold synthetic data only. | High: owner must accept in writing before real client data | Owner (risk acceptance) | **Escalation**; synthetic data only until then |
| 18 | **No per-IP concurrency cap on public and `/api` routes.** W1.1c bounds request bodies (64 KB, 10 s deadline) but not concurrent requests per client, so one client can hold many sockets and buffers at once. Found 27 Nov (sme-security, W1.1c round 2). **Built on w1.1e** (/api 10, /register 4, uploads 2, global upload ceiling 16); round 2 security found no bypass, but the Program.cs wiring is unpinned (round 3 required). **Open risk, needs the owner's accept or reject:** eight addresses or /64s each holding 2 slow uploads can fill the global ceiling of 16, bounded by the 10 s body deadline and the 240 B/s floor, so everyone else gets 503 until they stop reconnecting. A per-IP-per-minute upload rate would close it. **Decided 27 Nov (supervisor-decisions-2026-11-27.md #3): fix, not accept.** The per-IP upload rate goes into W1.1e.2. | Blocks public exposure of W2's `/register` and `/api/public/*` (W2.2 round 3 item 2) | W1 (W1.1e); W1.1e.2 cross-staffed to W5 on 27 Nov (branch w1.1e.2 from 041f368f; W1 is blocked on owner actions) | W1.1e.1 APPROVED; the upload rate is in W1.1e.2 |
| 19 | **Staff sign-out does not revoke the session on the server** until W1.1b merges. A copied staff cookie still works after logout, and the test `staff-queue.spec.ts` "replay after logout" is a ledgered skip. Business-actor authz rows on the staff endpoints have not run either: W1.1b's merge must regenerate the ledger and show them passing. Found 27 Nov (sme-qa, W4.2 round 3). | High for a pilot; demo-acceptable only with W1.1b merged | W1 (W1.1b merge) | Waits on the owner-gated W1.1b merge |
| 20 | **Staff login with an empty password gave a 500** (Argon2 threw on an empty input). Fixed on main at 041a012: it's now a normal failed login, at equal cost. **Still open, pre-existing:** main's `/api/auth/staff/login` has no per-IP or per-tenant throttle, so a client can keep a known staff account locked out (10 bad attempts per 15 min) and spend Argon2 memory, and it has no auth body limit (Kestrel's 30 MB default). W1.1b's auth limiter and W1.1c's 4 KB auth body limit close both when they merge. | Medium until W1.1b and W1.1c merge | W1 | 500 fixed; throttle and body limit wait on the W1.1b merge |
| 21 | **Upload abuse and scanner availability** (W2.4 reviews, 27 Nov).<br>(a) About 26 sources can exhaust a tenant's daily upload cap for everyone. Refusals are not yet logged (W2 round 5 item 4 fixes the logging, but not the residual).<br>(b) Poison files that time clamd out are retried forever (round 5 item 5).<br>(c) The scanner credential lives in the web process; a separate worker process is needed before wide exposure.<br>(d) No re-scan of `clean` files against newer signatures.<br>(e) EICAR proves only whole-file signatures; real malicious-PDF detection depends on the signature database and is untested. The pilot must test real samples and monitor the freshclam age.<br>(f) Encrypted PDFs are refused as infected (`AlertEncrypted`), which is a user-facing limitation to tell residents. | High before public exposure; (f) is a product decision | W2, W6; owner for (f) | Open |
| 22 | **Connection pool sizing.** Code defaults: App 100 + Auth 100 + Scanner 4, against Postgres' default `max_connections=100`.<br>**Measured (W2, 27 Nov):** the body stream holds no App connection, because antiforgery reads the body before the connection opens. File staging did: 4 of 12 uploads reached staging against a pool of 4. Fixed on w2.4-scanner (77a4de7): the request pauses its connection while files are written, and 12 of 12 reach staging. Security review pending.<br>**Deploy:** w6/deploy-1 sets App 30 + Auth 10 + Scanner 4 = 44, within `max_connections` 100 minus a reserve of 20, with `idle_in_transaction_session_timeout` at 6 min. | High before public exposure | W2, W6 | Code fix in review; deploy config in deploy-1 round 1 |
| 23 | **Export and outbox directory ownership; unaudited role refusals** (W5.1 round 3, 27 Nov). The startup check makes the export store and mail outbox mode 0700, but does not compare the directory owner with the process euid. If the service runs as root, `chmod` succeeds on a directory someone else owns. A role-denied 403 on the export routes is not audited. Planned: a startup refusal when euid is 0 (W6's image runs as uid 10001), and an `export.request_refused` audit for role denials. **Built on w5.1 (66a296f)**: the root refusal, the owner-versus-euid check before chmod, and the role-denied audits; round 1 REJECT narrow (the audit can be flooded with random job ids). **Also open (27 Nov):** the `DataProtection:KeysPath` key ring gets no owner or mode check, so a foreign-owned key directory could forge session cookies or decrypt TOTP secrets. | Medium before pilot | W1, W6 | Built on a branch; round 2 |
| 26 | **Export files are never deleted** (W5.2 round 1, 27 Nov). Finished ZIPs (after the 1-hour download window), files of failed or abandoned jobs, and stale `.part` files stay on disk forever. They hold tenant personal data (business contacts, submitter emails, answers). **Also (W5.2 round 2):** an `abandoned` job counts toward the 3-per-24h cap, so if the scanner process is down, three spaced retries lock a tenant out of exports for 24 hours. | Blocking before any real data | W5 (W5.3, the retention sweep) | **Closed on branch 27 Nov** (w5.3 7ee78c0a, including W5.4's unmounted-volume refusal): database+security APPROVE narrow (W5.3-round1.md), 7 follow-ups checked by the supervisor. Applies once w5.3 is merged (integration step 6, behind the owner's W1.1b merge). The cap rule for abandoned jobs is fixed in 012 |
| 25 | **A business owner cannot reset a forgotten password** (W9, 27 Nov). A claim link works only for a mailbox with no account, and there is no reset flow. For the demo the portal's contact line says to contact the tenant, but staff have no tool to help. | Blocking for a pilot with real owners | W1 (auth) after the demo | Open (supervisor decision #12) |
| 24 | **Every browser write is refused behind the planned TLS proxy** (W8 code F2, 27 Nov). `SameOriginWrites` compares Origin with `request.Scheme`, but the app honours only `X-Forwarded-For`, not `X-Forwarded-Proto`. Behind deploy-1's TLS-terminating proxy, `Scheme` is `http`, so every legitimate POST or PATCH (staff decisions, the claim invite, exports, business edits, logout, and the portal page POSTs) gets 403 `cross_site_request`. The tests miss it because the proof overlay serves TLS from Kestrel. | Blocking for a pilot behind a proxy; not for the demo, which serves TLS from Kestrel | W5, cross-staffed 27 Nov (W1.1e.2: XForwardedProto from trusted proxies, plus a test); W6 (deploy-1 proof through a plain-HTTP proxy) | Open |
| 14 | **Proposal and build contract absent from the repo.** Charter escalation 3 (proposal §5, §9, §14) cannot be checked. | Unknown | Owner | **Escalation** |

Out of the demo, recorded as debt in NOTES §6: segments, export jobs as a feature, outreach.

## Critical path to 8 Dec

W1.1a (008) -> W1.1b (business sessions and claim) -> W3 (business portal) -> flow 2. Flow 2 is the longest chain.

W2 (flow 1, flow 4) and W4 (flow 3) do not depend on W1.1b. They start now, in parallel.
W5 (flow 5) follows W3. W6 builds the flow 6 screen-reader test, CI and the gate throughout.

Throughput so far is about one reviewed slice per workstream per day, with two review rounds on the
hardening slices. About 20 slices remain across three feature streams, so roughly 7 working days if
nothing slips. That leaves 2-3 days of margin before 8 Dec.

## Decisions only the owner can make (charter §1)

Status on 27 Nov, from `docs/reviews/owner-rulings-2026-11-26.md`:
- 1 is decided: option (a), ruling 1.
- 2 is done: GitHub Actions is live, ruling 10.
- 3 is decided: ClamAV sidecar and the mounted volume, ruling 2.
- 4 and gap 17 are **still open**. Until the proposal is in `docs/`, every contract decision is recorded as unverified against it (ruling 7).

The original text follows.

1. **Hosting for the pilot** (escalation 4: money / vendor). A container host plus Postgres 16 **with a
   true superuser for migrations**. Every security-definer function since 002 relies on it, not only 008
   (sme-database, 26 Nov). Managed services such as RDS, Cloud SQL and Azure Database for PostgreSQL do
   not grant a true superuser. So the options are:
   - (a) self-managed Postgres on a VM or in a container, with backups we run;
   - (b) a provider that gives a real superuser;
   - (c) a redesign so migrations run as a non-superuser owner. That means owner roles with BYPASSRLS on
     managed Postgres. It is about 1-2 days of work and re-review, and it is not planned.
2. **A git remote with CI** (GitHub is assumed from the existing workflow file). Until then "CI green" cannot be claimed.
3. **Attachment storage and scanning** (escalation 4). Object storage plus a malware scanner, or an
   explicit decision that the demo stores files on local disk with `scan_status = 'pending'`.
4. **Put the proposal and `BUILD-CONTRACT.md` in `docs/`** so the build can be checked against what was sold (escalation 3).

If any of these is not decided by 1 Dec, the demo can still run on a single local or hosted instance.
A pilot with real client data cannot.
