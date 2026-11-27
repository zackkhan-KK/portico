# W3.2: flow 2 on W1.1c

Base: W1's `w1.1c` ce6bcd2 (contains W1.1b 212465d, claim invitations, the empty-password fix). Merged onto it: W3.1 (d849e74), W1's side
winning in RequestDb, SessionContextMiddleware, BusinessAuthEndpoints. Every log's first line is the head SHA it ran at.

## Evidence (head 206d61c unless stated)

| what | where | result |
| --- | --- | --- |
| Served ledger-mode run: `bin/serve-app.sh`, accounts provisioned, `CI=true`, authz + e2e, on a `docker run --rm` Postgres | `ledger/` (`scripts/ledger-run.sh`) | 301 passed, 17 skipped, 0 failed, 0 flaky; `skips:check` clean, the committed ledger reproduces |
| The run before it, same head | `ledger-flaky-206d61c/` | 300 passed, 1 flaky (the W4.2 test "a retry that fails again puts focus on the new alert"); not a clean run, kept, and its `skips:write` was reverted |
| dotnet, default class order and reverse | `final/` (`scripts/dotnet-both-orders.sh`) | 925 of 925 in each, at f0d61d8 (the code is the same at 206d61c; the later commit adds only logs) |
| The three dotnet failures the integration produced, each red then green | `integration-fixes/` | `full-run-before/` (922 of 925 in both orders), then the fixes |
| Red for each staff page, by removing the page | `red/page-staff-business-removed-red.log`, `red/page-staff-exports-removed-red.log` | invite page: 3 of 6 fail; export page: 2 of 6 fail; the other tests of the class pass because they assert the page is absent or redirects |
| The invite button never showed on the real endpoint | `red/page-invite-real-endpoint-red.log` then `-green.log` | red 1 of 6, green 6 of 6 |

Flow 2 (staff invites, outbox link, claim, sign in, edit an allowed field, see it, a protected field refused, another organisation gets 404) is
`e2e/flows/f2-claim-and-update.spec.ts` (6 tests) plus `e2e/business-portal.spec.ts` (9 tests, including the 320 px reflow, JavaScript off, and
the other-organisation 404 on its own host), all passing in `ledger/run.log`. axe runs inside those specs and in `a11y-sweep` (business sign-in,
claim landing: axe, keyboard, 320 px).

The scripts under `scripts/` start their own throwaway Postgres (or, for dotnet, Testcontainers); nothing is dropped and no role is altered
outside the cluster a run created. `ledger/`, `integration-fixes/` and `final/` were measured after the rule that each run gets its own
Postgres; earlier runs on a shared container are not part of the evidence.

## Additions that change W1's files (for W1 to take or refuse)

1. `Features/Auth/BusinessAuthEndpoints.cs`: `LoginCoreAsync` and `ClaimCompleteCoreAsync` are `internal static` cores the endpoints call (the
   flag only chooses the route; the database still decides the actor); `ClaimInfo`, `ReadClaimAsync`, `MinNewPasswordLength`, `MaxTokenLength`
   are `internal`; `BusinessPageAuth` (the pages' one door to sign-in and claim) is appended. The pages call these, never AuthDb directly.
2. `Infrastructure/Http/AuthRateLimiter.cs`: `RateLimitedResult.RetryAfterSeconds` is public (the pages say how long to wait).
3. `Infrastructure/Session/SessionContextMiddleware.cs`: the default-deny 401 for `/api/staff` and `/api/business` sets `Cache-Control: no-store`
   and `Vary: Cookie` (W1's version sent it bare; `BusinessRecordsTests.Without_a_business_session_...` caught it).
4. `Infrastructure/Http/PublicUrls.cs`: the slug regex is `\A...\z`. It was `^...$`, which accepts "lakeforest\n" as a tenant slug
   (the old S13 test, now asking `PublicUrls`, caught it). Low severity (Kestrel will not carry a newline in Host) but a real regression of a pinned rule.
5. `api/openapi.yaml`: `x-min-role: staff_viewer` and `staffSession` on the document download and forms operations (W1's contract test requires them).
6. `tests/Portico.Api.Tests/StaffGateTests.cs`: the unbuilt ledger no longer lists `GET /api/staff/businesses/{id}` (it is built).
7. `Web/TenantPageModel.cs` (W3's): the tenant comes from `PublicUrls.TenantSlug`, and the anonymous context from W1's `EstablishAnonymousAsync`.
   W1's tree has no `Web/` folder; a main plus W1.1c merge must carry this.

Rig and test changes (not product code): `bin/serve-app.sh` and `tests/scripts/e2e-local.sh` give the served app its `portico_auth` login, the
public base URL with the port, and lift three test-only ceilings (staff requests per minute, the sign-in limiter's per-address budget, the
per-business invitation cooldown; each is proven by the .NET suite, none is lifted in production); `tests/E2eProvision` sets the tenant before
it gives the unclaimed record a contact email (W1.1c's trigger refuses a change with no tenant in context) and mints claim links;
`tests/authz/matrix.ts` sends `{}` to the invitation route (SameOriginWrites answers 415 to a body-less write before the role gate);
`tests/authz/matrix.spec.ts` drops and re-opens a role's cached session after a logout row (server-side sessions end it);
`tests/e2e/a11y-sweep.spec.ts` accepts a link as the way forward on the claim landing with no token (it says the link is not valid and offers sign-in);
`tests/e2e/flows/f2-claim-and-update.spec.ts` heading pattern also matches "applications".

## Not built, and open

* The export page shows no server-rendered status (it needs the W5.1 endpoint served; today the page is 404 and the matrix rows wait on it).
* No link from the staff queue to the business page.
* `staff-queue.spec.ts` "after sign-out the old cookie is refused" is still the main-branch hard skip on this tree. W4.2.1's self-detecting
  version (7c812aa, own sessions) turns it into a pass here once it merges, which is worth measuring on the integrated tree.
* "A retry that fails again puts focus on the new alert" (W4.2) flaked in several served runs (here: `ledger-flaky-206d61c/`; also once in W4.2.1's first run). Not mine; for the W4.x backlog.
