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
| 9 | **No deployment.** No hosting, no container image, no environment config, no backups, no monitoring. | Blocking for a pilot, not the demo | Owner decision | **Escalation** |
| 10 | **No git remote, so CI has never run.** Every green result so far is local. | High | Owner decision | **Escalation** |
| 11 | **File storage and malware scanning** for attachments: `scan_status` exists, but there is no storage service and no scanner. | Blocking for a pilot | Owner decision | **Escalation** |
| 12 | **The 8,000-record migration** has a generator for synthetic data only. The client's real data path and claim invitations (mail) are not built. | Blocking for a pilot | W3, W5 | Later |
| 13 | **Rate limiting and lock-timeout auditing.** Login is DoS-able by one email address; this is known and deferred. | High before public exposure | W1.1b | Next |
| 15 | **A business can approve its own registration** and rewrite or delete its documents, including setting `scan_status='clean'`, with no audit row. `submission_access` and `submission_document_access` (002) are `FOR ALL` with a business branch. Found by sme-security on 26 Nov, and verified unchanged since 002. | Blocking (authorization, non-negotiable) | W7 round 2 (migration 009) | Dispatched |
| 16 | **No manual screen-reader pass.** Flow 6 is automated with axe and focus assertions only. Real NVDA and JAWS (on Windows) and VoiceOver (macOS and iOS) need a person. iOS may not announce the error summary after a failed submit. | High for flow 6. Proposal §10's conformance report cannot be issued without it (DESIGN-DIRECTION §6). | **UNASSIGNED.** The owner must name a person. Estimate about 18 h: a keyboard-only pass of the six flows (3 h); a screen-reader pass with NVDA+Firefox, JAWS+Chrome, VoiceOver macOS Safari and VoiceOver iOS Safari across the six flows (12 h); and a recorded write-up (3 h). Session 1 covers flows 1, 3, 4 and 6 after W2.1 and W4.2 merge. Session 2 covers flows 2 and 5 after W3 and W5. | If no one is named by cycle 9, escalate under charter §1.2 (scope at risk) |
| 17 | **Row-level security trusts identity that the app sets.** Since 002, `portico_app` sets `app.tenant_id`, `app.actor_type`, `app.staff_id` and `app.account_id` itself. RLS stops missing-filter bugs and cross-tenant mistakes. It does NOT stop a SQL injection on the app connection from acting as any staff member in a tenant. W1.1b moves session minting and claim-link issue to a separate `portico_auth` role, so injection cannot create a login. The wider gap needs signed session context, which is a design change after the demo. Found 27 Nov (sme-security, sme-database). | High: owner must accept in writing before real client data | Owner (risk acceptance) | **Escalation** |
| 19 | **Public attachments are guarded by a database quota that is a BACKSTOP, not a rate limiter, and NO limiter covers `/register` today.** `issue_upload_intent` (011) counts COMMITTED uploads (every intent, consumed or not, by `created_at`) under a per-tenant lock: per source 50 uploads an hour and 200 MiB over 24 hours; per tenant 2000 an hour and 5 GiB over 24 hours. So **disk growth is bounded to about 5 GiB per tenant and 200 MiB per source per 24 hours; it is NOT a bound on what a tenant holds in total** (consumed documents stay until a retention policy removes them, which does not exist yet), and the request cap is 56 MB. The lock is held to the end of the request's transaction, so the app stages every file before the first intent and the function waits for it at most 3 s (55P03, answered as "try again later"). It does not slow a visitor down, and a determined sender who rotates /64 networks is not stopped by it. **Public exposure is gated on gap 18 (W1's per-IP concurrency cap on public and `/api` routes) and on a concurrency cap on POST /register** (one reverse-proxy or in-app limit, set below the number of requests the host can read bodies for at once: the body deadline is 300 s). **Planned, not built:** a prune of CONSUMED intents (they are tiny and kept as the record of an upload; prune after 30 days in the scan worker) and a retention policy for consumed documents. | High before public exposure | W1.1b, W2 | Open |
| 20 | **Behind a proxy every visitor shares one quota bucket until trusted forwarded headers are configured.** The source of an upload (`ip_hash`) is the connection's `RemoteIpAddress`. Behind a reverse proxy or load balancer that is the proxy's address, so the per-source caps (50 uploads an hour, 200 MiB a day) would apply to ALL visitors together and the first busy hour would refuse everyone. Before exposure: configure ForwardedHeaders (KnownProxies or KnownNetworks of the proxy, `X-Forwarded-For`), test that a spoofed header from an untrusted client is ignored, and look at one real upload's `ip_hash` to confirm it differs by visitor. Also: run the pre-flight count in the 011 header (non-conforming checksums) before applying 011 to a database that holds data. | High before public exposure | W1, W2 | Open |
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
