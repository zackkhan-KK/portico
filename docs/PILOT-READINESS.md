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
| 1 | **No user interface at all.** There are 0 Razor pages, so nothing a resident, business or staff member can use. | Blocking | W2, W4, W3 | W2 and W4 dispatched 26 Nov |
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
| 17 | **The API process holds BOTH database logins** (`ConnectionStrings:App` and `ConnectionStrings:Auth`). The portico_auth / portico_app split (migration 010) protects against an injection in the request path: a request-path compromise can no longer mint a session or a claim link, rewrite a staff member, or bind a business. It does not protect against code execution in the API process, which can use either connection. A signed session context (removing app-settable identity settings) is a design change after the demo. | Owner risk acceptance | W1.1b | **Accepted for the demo** |
| 18 | **No per-IP concurrency cap on public and `/api` routes.** W1.1c bounds request bodies (64 KB, 10 s deadline) but not concurrent requests per client, so one client can hold many sockets and buffers at once. Found 27 Nov (sme-security, W1.1c round 2). | Blocks public exposure of W2's `/register` and `/api/public/*` (W2.2 round 3 item 2) | W1 (W1.1c follow-up) | Open |
| 19 | **Do not deploy behind a reverse proxy or load balancer until `ForwardedHeaders` with `KnownProxies` is configured.** Behind one, every client's TCP peer is the proxy: the per-IP sign-in limit becomes one shared budget for everyone and audit rows record the proxy's address. The limiter deliberately never trusts `X-Forwarded-For`. | Blocking for any hosted deployment | Deployment slice | **Open** |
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
