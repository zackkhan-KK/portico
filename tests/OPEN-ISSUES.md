# Open issues raised by the test harness

The harness owns `tests/` and CI only. These need changes elsewhere. They are
drafted here because `portico-build/` has no issue tracker yet; file each one
and delete it from this list when it is resolved.

## P0

**1. `docs/BUILD-CONTRACT.md` is missing** (owner: Lead)
The README links to it, but it is not in the repo. The six demo flows (`e2e/flows.ts`)
and the colour-token location are therefore *inferred* from `api/openapi.yaml`,
the schema and the form definitions. Please add the contract; the harness will
reconcile F1–F6 against it.

**2. RESOLVED in 443899e** (verified). `setup.sh` now runs the isolation suite in its own database and exits 1 on failure.
Kept here for the record: `setup.sh` used to hide isolation-test failures, and its seeding order made them fail (owner: DB/W0)
Verified: `setup.sh` loads `db/seed/001_lakeforest.sql` and then `000_test_fixture.sql`.
The fixture's `insert into tenant ... ('lakeforest'), ('othercity')` hits `tenant_slug_key`,
so `othercity` is never created and assertion 2 fails
(`staff in tenant B sees only its own 1 business: expected 1, got 0`). `| grep ... || true`
then swallows the exit code, and the README says "All ten should print pass".
On a fixture-only database all ten pass (`tests/db/isolation.spec.ts`, CI job `postgres16`).
Fix: run the isolation suite in its own database, and drop `|| true`.

**3. Rate limits will 429 the matrix and e2e** (owner: API, Platform)
The contract sets 5 submissions/hour and 20 per day per IP, on both `POST /api/public/submissions` and
`POST /register/{key}`. The matrix alone sends 8 + 8 + 1 probes (17) at those two routes from one CI IP, before any
e2e spec submits. A test-environment override is needed
(config, not a code path that ships enabled).

**4. Test accounts and fixture reset** (owner: API, Platform)
Provide a command that provisions the accounts in `PORTICO_TEST_ACCOUNTS`
(shape: `tests/fixtures/accounts.ts`). Staff need one account per role, each with
its own TOTP secret, plus a staff_admin on a second tenant. The harness can't create
these, because password hashing and TOTP enrolment belong to the app. Also reset the
fixtures before each run: F2 claims `unclaimedBusinessId`, F3 changes `submissionId`'s
status, and F2 edits the owner's phone number.

## P1

**5. The contract has no request or response schemas** (owner: API)
The harness *assumes* these shapes: login `{email, password}`, MFA `{code}`,
submission `{form, version, data}`,
`/api/business/me` → `{businesses: [{id, legal_name}]}`, staff business → `{legal_name, contact_email}`.
Attachments are multipart parts of `POST /register/{key}` (there is no upload endpoint); the matrix asserts the bare, token-less POST as 400 for every role.

**6. Contract doesn't declare 401 and 403 per operation** (owner: API)
The matrix asserts these, so please confirm or correct:
- no session → 401
- wrong audience (staff cookie on `/api/business/*` and vice versa) → 401
- insufficient staff role → 403
- another tenant's session replayed on this host → 401
- an unknown claim token → 410, the same as an expired one, so there's no token oracle

**7. Tenant resolution in dev/CI** (owner: API, Platform)
Node doesn't resolve `*.localhost` on macOS (Chromium does). The cross-tenant
matrix needs two tenants reachable at two origins. How does a local or CI app map host to tenant?

**8. Mail sink** (owner: Platform)
F2 reads the claim invitation from the app's file outbox (`PORTICO_OUTBOX_PATH` = `Mail:OutboxPath`, W1.1c; docs/reviews/W3-contract.md), not Mailpit. Non-production must never send real mail: the only mailer writes files.

**9. Nowhere to read audit rows** (owner: API)
F3 (decision audit, `business.read`) and F5 (export count reconciliation) query the
database through `DATABASE_URL`, because the contract has no audit read endpoint.
Either provide a read-only DB role for tests, or add a staff audit endpoint.

**10. Export has no status or download endpoint** (owner: API)
The contract only has `POST /api/staff/exports` → 202, so F5 goes through the UI.

**11. Registration letter has no endpoint** (owner: API, Web)
`home_occupancy.on_accepted.generate_document` exists as data only. No branch has an endpoint or a link for it. The charter's six flows do not include it
("the second form type with no form-specific code"), so F4 stops at the reviewer decision and no longer asserts a letter. Reopen this item if the owner puts the letter back in scope.

## P2

**12. UI routes are assumed** (owner: Web)
They live in `tests/e2e/routes.ts`, and that file is the only thing to change.
Labels and buttons are matched by accessible name.

**13. Portico design tokens** (owner: Design, Web)
Please publish `design/portico-tokens.json` as `{ "color": {name: "#hex"}, "contrastPairs": [{fg, bg, use: "text"|"large-text"|"non-text"}] }`.
Every token has to appear in at least one pair. The contrast test runs as soon as the file exists.
Tenant branding is runtime data and only seeded tenants are tested, so the app should also
check brand colours against `BRAND_CONTRAST_POLICY` (`tests/lib/colour-tokens.ts`) when they're saved.

**14. RESOLVED.** `portico-build/` is now its own repository, so the workflow will run.

**15. Contract drift: `GET /api/staff/businesses` (list) is implemented but not in `api/openapi.yaml`** (owner: API) — P1
It's in `src/Portico.Api/Features/Staff/StaffBusinessesEndpoints.cs`, but the role matrix is driven by the contract,
so this endpoint has no authorisation coverage. Please add it to `openapi.yaml`. The harness will then fail until
it has a matrix row, which is intended; I'll add the row (expected: viewer, reviewer and admin get 200, everyone else 401).

**16. Ownership: `tests/Portico.Api.Tests/` lives in the harness's directory** (owner: Lead)
I was given ownership of `tests/` and the API workstream's xUnit project is there. I've left it untouched and
added a `dotnet test` job to CI for it. Please confirm the split: the API workstream owns `tests/Portico.Api.Tests/`,
and the harness owns everything else in `tests/` plus CI.

**17. The psql isolation suite no longer runs in the harness** (owner: W6) — P2
`db/tests/isolation_test.sql` now captures ids with psql `\gset` before `set role portico_app` and
references them as `:'var'`. That bootstrap is required from migration 003 onward. The PGlite runner
stripped psql meta-commands, so it failed with `syntax error at or near "set"`, and
`tests/db/isolation.spec.ts` was deleted. The suite runs with real psql in `setup.sh` and the CI job `postgres16`.
Later, port the three psql suites (`isolation_test.sql`, `security_003_test.sql`, `hardening_005_test.sql`) to a
driver-agnostic form, with ids captured by the runner and passed as parameters, so the harness can run them too.

## W3.2 round 1 notes (docs/reviews/W3.2-round1.md)

**18. What asserts the staff business-detail route's minimum role now** (item 23)
`GET /api/staff/businesses/{id}` was on `StaffGateTests.KnownUnbuilt` ("business detail: W3/W4 staff pages"). It is built, so W3.2 removed it
from that ledger (the test fails on a stale entry). Its minimum role (staff_viewer) is now asserted by
`StaffGateTests.Every_api_staff_route_carries_the_minimum_role_the_contract_names` (the route is in `api/openapi.yaml` with `x-min-role`, and the
test compares that to the `RequireStaff` on the endpoint), and `tests/harness/contract.spec.ts` ("every /api/staff operation declares x-min-role").
The page that fronts it is pinned by `StaffBusinessExportPagesTests` (a viewer is told why not, not offered the invitation: mutant
`artifacts/w3/w3.2/round1/red/mutation-offer-invite-to-viewer.patch` is caught; and a read audits: `mutation-drop-business-read-audit.patch`).

**19. `claim_failed` audit growth** (item 27, optional) — P2
An unauthenticated caller can make the claim endpoints write an audit row per failed attempt. The sign-in limiter bounds it per address, and the
served test app lifts that budget (`RateLimit:Auth:*`), so the .NET suite is what proves the bound. Decide whether failed claims should be counted
in a table with a cap or sampled before the pilot; until then the audit log can grow by the limiter's rate per address.

**20. The served e2e run no longer exercises three W1.1c ceilings** (item 3)
`bin/serve-app.sh` lifts the sign-in limiter's budget (`RateLimit:Auth:PerIpPerMinute`, `PerEmailPerMinute`), the per-business invitation cooldown
(`Invitations:PerBusinessCooldownSeconds`) and the staff ceiling (`Limits:StaffRequestsPerMinute`) for the test app only. CI's served run
therefore does not prove them; `AuthRateLimiter`, `InvitationThrottleTests`, `StaffRateLimitTests` and `RigCeilingGuardTests` (the host refuses to
start with them lifted outside Development and Testing) do.

**21. The invitation mailer is a file** (item 28) — P1
`FileOutboxClaimMailer` is the only `IClaimMailer`; the staff page and script say "ready in the outbox, not emailed". Its message text still says
"has a record with the City" (W1's file). A real mailer sets `IClaimMailer.Delivery` to `Email`, and the page then says it was emailed.
