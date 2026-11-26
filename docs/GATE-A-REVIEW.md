# Gate A review — 26 Nov

## W1.1a, migration 008 (definer hardening): run 1 REJECT, rework sent

Evidence for run 1 is in `artifacts/w1/w1.1a-run-1/`:

| Check | Result |
| --- | --- |
| dotnet | 52/52 |
| harness | 88/1 |
| setup.sh | 10/20/12/7/21 |
| definer_008 | 48 |
| supervisor red on 001-007 | S1: 13 functions owned by postgres |

| Reviewer | Verdict |
| --- | --- |
| sme-qa | REJECT |
| sme-database | conditional APPROVE |
| sme-security | APPROVE with two mediums |

The 008 file is amended in place, because it has not been applied anywhere.

- **A1 (HIGH).** The tenant walls of the definer policies are unproven. Only the `staff_user` select policy is exercised.
  Needs: tenant-B fixtures, cross-tenant read, insert and update denials as `portico_definer`, and a mutation red.
- **A2.** The legacy role-less `audit_append` is OR-ed in, so the definer can write a `staff` audit row.
  Needs: a restrictive insert policy and a test.
- **A3.** `claim_business` binds a caller-supplied `p_account_id`. This is Gate A requirement 3, which never landed.
  Needs: require the business actor and `p_account_id = app_account()` with the account in the tenant, plus a restrictive with-check.
- **A4.** The 3 s `lock_timeout` raises 55P03, which the app returns as 500.
  Needs: map it to the identical 401 with a rolled-back unit of work, and a two-connection test.
- **A5.** Fix rollback (no `reset search_path`). S1 becomes set equality with F-checked functions. A header rule for later definer functions.
  Wire definer_008 into setup.sh, CI and status.sh, and add a registration guard that fails on an unregistered `db/tests/*_test.sql`.
- **A6.** Column-scoped tenant grant, explicit helper EXECUTE grants, an early superuser check, a `pg_has_role` membership guard
  in 008 and `DbRoleGuard`, test pre-clean and tenant-scoped lookups, the F1 vacuous fix, an exact privilege matrix, and SQLERRM checks.

Deferred to later W1 slices: rate limiting, try-lock, auditing lock timeouts, and narrowing `record_auth_event`'s list.
Deferred to W2: `public_submit` idempotency-key entropy.

---

## GATE A: PASS (run 6, merge 21bd06c, 26 Nov)

Evidence: `artifacts/gate-a/run-6/MANIFEST.md`.

| Check | Result |
| --- | --- |
| dotnet | 52/52 |
| harness | 88 expected, 1 skip, 0 unexpected |
| setup.sh | 10/20/12/7 |
| staff_login_007 | 21 |
| 001-007 applied twice | clean |
| red proof without `begin_staff_login` | 5 red, 30 guesses instead of 10 |

All four SME reviewers approve, and the user approved 007. W1 starts alone.

Non-blocking follow-ups from the final sme-qa review, assigned to the W1 test work:

- poll `pg_locks` for a waiting advisory lock before the 1.5 s check (removes the timing-only inference);
- ±1 skew exclusion in `Mfa_verify_waits_for_the_account_lock`;
- verify-step tests for the `suspended`, `mfa_not_enrolled` and `identity_mismatch` rejections.

Merged after the gate: `d3b9fab` wires the five suites into setup.sh, CI and status.sh (sme-qa APPROVE).
Evidence: `artifacts/main/d3b9fab-suites-007/`. Open follow-ups from that review:

- the `PORTICO_TESTS_DIR_FOR_SELFTEST` warning goes to stderr only, so the success line should also say SELFTEST;
- nothing checks that every `db/tests/*_test.sql` is registered, and the three lists are kept in sync by hand. This is the
  same class of bug that left 007 unwired. Add a guard in setup.sh and CI that fails on an unregistered suite file;
- the 005/006 header comments still say the suites run "on a seeded" database, but they need a fresh database now.

---

## Run 5 (W0 rework 47410b6, trial merge): tests green, one narrow REJECT

Artifacts are in `artifacts/gate-a/run-5/` (trx, Playwright JSON, psql logs, MANIFEST.md):

| Check | Result |
| --- | --- |
| dotnet | 45/45 |
| harness | 88 expected, 1 skip, 0 unexpected |
| setup.sh | 10/20/12/7 |
| staff_login_007 | 21 |
| 001-007 applied twice | clean |

Re-review:

| Reviewer | Verdict |
| --- | --- |
| sme-security | APPROVE |
| sme-database | APPROVE |
| sme-api | APPROVE |
| sme-qa | REJECT |

The user also independently verified 007 (70/70 on database suites) and approved it.

The merge was aborted on one point. The concurrency tests do not prove `begin_staff_login`:
`record_staff_login_failure`'s `for update` alone still yields a lock, so asserting `failed_logins >= 10`
and `locked_until` set would pass with the advisory lock deleted. That weak assertion came from the
supervisor's own R1 brief. Rework R8-R10 was sent with exact assertions.

### Standing requirements added 26 Nov

- **Artifacts.** Every gate claim commits its evidence under `artifacts/<gate>/<run>/`:
  - the dotnet `.trx`;
  - the Playwright JSON report;
  - the psql suite logs;
  - a MANIFEST naming the exact tree.

  Without them, the dotnet and harness numbers cannot be verified.
- **Migration 008** (W1, first deliverable):
  - the `portico_definer` owner role, with scoped policies, owning every security-definer function;
  - `set search_path = pg_catalog, public, pg_temp` retrofitted onto EVERY definer function in 003-006, not only 005/006;
  - then the W1 session and token functions.

### Deferred to W1 (from the run 5 reviews)

- the advisory-lock wait has no timeout, so a queue for one email can exhaust the pool. Use `pg_try_advisory_xact_lock` failing closed with the identical 401, or `lock_timeout`;
- attempts while locked keep the window full, so the account re-locks at expiry. Decide this together with unlock;
- a `PromoteToVerifiedStaffAsync` call-site guard: an architecture test allowing no raw `set_config('app.actor_type'` outside `RequestDb`;
- reset `failed_logins` through a definer function, or prove the staff-actor reset;
- un-audited verify rejections before the DB is reached (an invalid pending cookie);
- `login_attempt` retention;
- the count-side threshold case: 9 window failures with `failed_logins` at 10.

---

## Run 4 (W6 and suites merged; W0 + 007 trial-merged): tests green, review REJECT

On the merged tree:

| Check | Result |
| --- | --- |
| 001-007 apply twice | clean |
| `setup.sh` | 10/10, 20/20, 12/12, 7/7 |
| staff_login_007 | 14/14 |
| `dotnet test` | 39/39 |
| harness + db | 88 pass, 1 skip |

All four reviewers rejected the W0 fix anyway, so the merge was aborted and Gate A stays open.

| Item | Status |
| --- | --- |
| `6c57ff0` W6 schema reader | merged |
| `ad9bdec` suites in setup/CI/status | merged |
| W0 fix (cf36dea, cbfce73) | REJECT by sme-security, sme-database, sme-api, sme-qa. Merge aborted |

Blocking items, sent to W0 in one pass:

- **R1 (HIGH, all four reviewers).** Removing `for update` made the lockout check-then-act, so a parallel burst gets N guesses.
  Ruling: a definer `begin_staff_login` taking `pg_advisory_xact_lock` per tenant+email before resolve, plus `for update` inside 007. Needs a concurrency test, shown red first.
- **R2.** 007 test L5 is vacuous. Set `failed_logins=9`, then mutate each count filter.
- **R3.** Test isolation: dedicated fixture users, and clear `login_attempt`.
- **R4.** Assert the failure audit rows: `auth.login_failed`, `auth.locked`, hashed email only.
- **R5.** `auth.locked` only on the transition into lock. Locked and verify rejections audit as `login_failed` with a reason.
- **R6.** `WriteAuthEventAsync` takes a closed C# action type.
- **R7.** Tenant-scoped success UPDATE, a named promote method, dead constants removed, and a 007 header covering rollback and the definer-owner dependency.

Ruled to W1 (first item of migration 008):

- a `portico_definer` owner role, because every definer function in 004-007 needs an owner that bypasses FORCE RLS;
- `search_path` backport;
- rate limiting, TOTP replay, unlock, `login_attempt` retention, HMAC email hash;
- declare the 403 in openapi.

---

## Run 3 (after 006): FAIL — W1 not restarted

The supervisor ran every check on a clean postgres:16, with all six
migrations applied twice.

| Check | Result |
| --- | --- |
| 001-006 apply, then re-apply | pass |
| isolation (fixture DB) | 10 of 10 |
| security_003 (own DB) | 20 of 20 |
| hardening_005 (seeded DB) | 12 of 12 |
| auth_audit_006 (seeded DB) | 7 of 7. **The database layer is 49 of 49** |
| `dotnet test` | **20 of 39**, unchanged from run 2 |
| harness + db | **79 pass, 4 fail**, unchanged from run 2 |

The database side is complete. The two remaining blockers are code only,
and nothing in `src/` or `tests/lib/` has changed since run 2.

- **W0.** `StaffAuthEndpoints.cs` must call the existing functions instead of
  querying tables:
  - login (`:78`) and MFA verify (`:143`) call `resolve_staff_login` and `resolve_session`;
  - lockout (`:181`) counts through `record_login_attempt`;
  - pre-auth audit (`:85`, and every `Actor.System` write) calls `record_auth_event`.

  Done means `dotnet test` reports 39 of 39.
- **W6.** Make the following changes, then confirm 0 failures:
  - fix the `tests/lib/schema-constraints.ts:3` regex to accept `if not exists`;
  - add the `GET /api/staff/businesses` matrix row;
  - wire the security, hardening and auth-audit suites into `setup.sh` and CI with exact counts.

---

## Run 2 (after 005): FAIL — W1 not restarted

The supervisor ran every check on a clean postgres:16, with all five
migrations applied twice.

| Check | Result |
| --- | --- |
| 001-005 apply, then re-apply | pass |
| Lake Forest seed | pass |
| isolation (fixture DB) | 10 of 10 pass |
| security_003 (own DB) | 20 of 20 pass |
| hardening_005 | 12 of 12 pass, but only on the **seeded** DB (needs the `lakeforest` tenant; it fails with `syntax error at or near ":"` otherwise) |
| `dotnet test` | **20 of 39, FAIL** |
| harness + db | **79 pass, 1 skip, 4 FAIL** |

### W0 rework, now the only blocker

**R1. `src/` never calls the 005 resolvers.** Login still reads `staff_user`
directly (`StaffAuthEndpoints.cs:78`), as does MFA verify (`:143`). Lockout
still counts `audit_event` (`:181`). Switch them as follows:

- Login and verify use `resolve_staff_login` / `resolve_session`.
- Lockout counts `login_attempt` through `record_login_attempt`.

**R2. Contract conflict: under 005, a pre-authentication event cannot be
audited.** This returns 500 for unknown accounts and wrong passwords.

- `005:105-110` requires `actor_type = app_actor_type()`.
- Before sign-in that value is `none`.
- `001:147` allows only `staff|business|system|platform`.
- `record_login_attempt` writes `login_attempt` only.

So `auth.login_failed`, one of the directive's five required auth events,
cannot be written. **Decision:** add a narrow security-definer function that
writes `actor_type = 'system'` for an allowlist of `auth.*` and `claim.*`
actions only, and asserts the session tenant. Folding it into
`record_login_attempt` is fine. Do not widen `audit_append`.

The Integration Owner writes this in 005, since nothing is deployed, or in 006.

**R3.** Re-run until `dotnet test` reports 39 of 39 with 001-005 applied.
Then add the QA tests (item 12 below).

### W6 rework

**W6-1. `lib/schema-constraints.ts:3` matches the literal `create table <name> (`.**
001 now says `create table if not exists`. Accept `(?:if not exists )?`. This
is 3 of the 4 failures, and it also breaks `npm run seed:lakeforest` in the
CI `postgres16` job.

**W6-2. The matrix row for `GET /api/staff/businesses` is still missing.**

**W6-3. `security_003` and `hardening_005` are wired into neither `setup.sh` nor CI.**
Add them, with exact pass counts. Hardening runs on the seeded DB.

The PGlite isolation spec is deleted; see OPEN-ISSUES #17.

---

## Run 1

For: W0 (Integration Owner) and W6 (harness). One pass. Every item below is
blocking unless marked otherwise. Fix all of them, then re-run the Gate A
commands at the bottom and report the exact output.

## Verdict

| Item | Verdict |
| --- | --- |
| `w0-app-skeleton` merge to main | **REJECT** |
| `003_fixes.sql` / `004_public_functions.sql` | **REJECT** (revise, keep numbering; no 005) |
| Harness (untracked `tests/`, `.github/`) | **REJECT** (small fixes) |
| API contract freeze | **NOT READY** (blocks W2/W4, not W1) |
| Gate A | **FAIL** |

## What was run (supervisor, clean postgres:16, all four migrations)

| Check | Result |
| --- | --- |
| 001-004 apply from empty | pass |
| Lake Forest seed on 001-004 | pass |
| `db/tests/isolation_test.sql` | FAILED at assertion 3; **fixed** (rewrite): 10 of 10 on 001-004 |
| `db/tests/security_003_test.sql` | 20 of 20 pass |
| Re-apply 003 | **FAIL**: `policy "staff_only" for table "staff_user" already exists` |
| `dotnet test` (fixture applies every migration) | **17 of 39 FAIL**: valid staff credentials get 401 |
| Harness `--project=harness --project=db` | 83 pass, 1 skip, **1 FAIL** (matrix row) |

The 39/39 and "20 assertions pass" claims were each true in isolation. Nobody
ran them together.

## W0 rework (owner: W0; you own migrations, nobody else writes one)

### Migrations 003/004

1. **Staff login is impossible on 003.** `StaffAuthEndpoints.cs:76,141` read
   `staff_user` as actor `none`; `003:30-41` makes it staff-only. Lockout
   (`:180-193`) counts `audit_event`, now staff-read-only, so it reads 0 and
   never locks.
   **Decision: security-definer functions, not an `auth` actor phase.** An
   `auth` phase would let any `/api/auth/*` request read every credential row
   in the tenant. Functions match the `resolve_tenant` precedent. Needed:
   - credential lookup by email;
   - record failure and record success, writing `login_attempt`;
   - session create, validate and revoke.

   Lockout counts `login_attempt`, never audit action strings.
2. **`FOR ALL` policies let non-staff write.** This applies to `003:51, 61, 78`
   and to the 002 `business_access`, `submission_access` and
   `submission_document_access` policies. Split each into `for select` (the
   current predicate) and `for insert, update, delete` (staff only). Business
   writes go through definer functions.
3. **The definer functions trust their callers' identifiers.** This covers
   `004:15, 23, 35, 64, 179`.
   - The first line of each function must be `if p_tenant is distinct from app_tenant() then raise exception ... using errcode = '42501'`.
   - `claim_business` must require `app_actor_type() = 'business' and p_account_id = app_account()`. Today it writes the caller's uuid at `004:200`.
4. **Definer owner and search path.**
   - Create a NOLOGIN `portico_definer` role that owns every definer function, with scoped policies `to portico_definer`. The functions must not depend on a superuser owner bypassing FORCE RLS.
   - Use `set search_path = pg_catalog, public, pg_temp` and `revoke temp on database ... from public`.
   - Run the db suites as a non-superuser owner.
5. **Tenant deletion and audit integrity.** `revoke insert, update, delete on tenant from portico_app`. Revoke delete on `business`, `submission`, `submission_document`, `submission_note`, `staff_user` and `business_account`. Add a `before update or delete or truncate` trigger on `audit_event` that raises.
6. **Missing columns that W1 needs** (W1 may not write migrations):
   - `staff_user.mfa_last_used_step bigint`
   - `staff_user.password_changed_at`
   - `business_account.password_changed_at`
   - `auth_token check (num_nonnulls(staff_id, account_id) <= 1)`
7. **`public_submit` idempotency** (`004:84-92`):
   - Use `insert ... on conflict ... do nothing`, then re-select. Today a concurrent duplicate raises 23505.
   - Return only the reference, never `business_id` (that is an existence oracle).
   - Require a key of at least 128 bits.
   - Cap `cardinality(p_storage_keys)` and the size of `p_data`.
8. **003 must be re-runnable.** Use `drop policy if exists` before every `create policy`.

### Tests

9. **DONE.** `db/tests/isolation_test.sql` was rewritten to capture its ids as
   the privileged role before `set role portico_app`. The ten assertions are
   unchanged. Verified: 10 of 10 pass on 001-002 and on 001-004 with real psql.
10. `security_003_test.sql` must also cover:
    - write denials for anonymous and business actors on every split table;
    - a foreign `p_tenant` on each function;
    - a foreign `p_account_id` on `claim_business`;
    - anonymous reads of `upload_intent`, `app_session`, `auth_token` and `login_attempt`;
    - `delete from tenant` denied.
11. Wire both suites into `setup.sh`, with exact pass counts.
12. `.NET`: add these tests (each one is currently unproven; deleting the code it covers leaves all 39 green):
    - login with a correct password on a suspended account returns the same 401 as an unknown account;
    - a user suspended mid-session gets 401 on the next request;
    - a user demoted from reviewer to viewer mid-session gets 403;
    - wrong TOTP codes count towards lockout;
    - an `/api/staff/*` probe with no `RequireStaff` returns 401 for anonymous and for pending-MFA callers (default-deny);
    - a seeded `staff_admin` covers every role in the role-gate Theory.

### API

13. **Unknown fields are stripped, and the rules say reject.** This is a
    non-negotiable.
    - Set `JsonUnmappedMemberHandling.Disallow` (`Program.cs:62-66`).
    - Map `BadHttpRequestException` and `JsonException` to 400 in the error envelope.
    - Add tests for an unknown field, malformed JSON and an empty body.
14. `SessionContextMiddleware.cs:130`: the comment names a tenant. Use
    `tenant.portico.app -> tenant`.
15. Audit event names: adopt the directive's five
    (`auth.login_succeeded`, `auth.login_failed`, `auth.password_reset`,
    `auth.mfa_enrolled`, `claim.consumed`). With lockout on `login_attempt`
    (item 1), renaming no longer disables lockout.
16. Move `tests/Portico.Api.Tests/` to `src/Portico.Api.Tests/`, per the directive.

Not in this rework (W1 owns these; they must land before any public exposure):
a per-IP and per-account rate limiter, connection-pool exhaustion via
`FOR UPDATE` held across Argon2 (`StaffAuthEndpoints.cs:76-86`), escalating
lockout and admin unlock, `ForwardedHeaders`/HSTS/`AllowedHosts`, and a
logout endpoint.

## W6 rework

1. Add the matrix row: `'GET /api/staff/businesses': { expect: staff(200, 200, 200) }`.
2. **Now failing.** `tests/db/isolation.spec.ts` strips psql meta-commands, so
   the rewritten isolation test's `\gset` and `:'var'` never reach the
   database (`syntax error at or near "set"`). Delete it, because the
   postgres16 CI job runs the same file with real psql and an exact count.
   `seed-load.spec.ts` loads only 001 and 002: make it load every migration.
3. In CI, run `security_003_test.sql` with an exact pass count, and add `set -o pipefail`.
4. `portico-tests.yml:132`: drop the `vars.PORTICO_WEB_SERVER_CMD != ''`
   clause. On main, an unset variable must fail the job, not skip it.
5. A 404 with `error.code = "tenant_not_found"` is a misconfigured base URL. It must fail, not skip.
6. Make `lakeforest.localtest.me` the default host in the harness and the accounts file.
7. Cut `scripts/waiting-report.ts`. Cut the tautological tests too: the
   `surfaces.spec.ts` status table, "there are six flows", and the
   `BLOCKING_IMPACTS` assertion.

## API contract freeze (before W2/W4 start; W1 needs only items 1-3 for auth operations)

1. Request and response schemas for every operation.
2. An `Error` schema with a closed code enum, referenced from every non-2xx response.
3. A status table per operation (400 vs 422, 401 vs 403, 404, 410, 429 with `Retry-After`).
4. One global rule for unknown fields.
5. Idempotency semantics on submissions, claim-invite and exports.
6. One `Page<T>` envelope and one rule for `limit`.
7. The missing endpoints the six flows need:
   - staff `me`;
   - logout;
   - submission detail;
   - upload completion;
   - document download;
   - audit read;
   - export status and download.

   Mark anything else "not in v1".
8. `securitySchemes` and `x-min-role` per operation.
9. A tenant-from-host rule with a base domain.

## Gate A commands (report exact output)

```
# clean postgres:16
for f in db/migrations/*.sql; do psql -v ON_ERROR_STOP=1 -f $f; done   # twice: must be re-runnable
psql -f db/tests/isolation_test.sql      # fixture-only DB: 10 pass
psql -f db/tests/security_003_test.sql   # own DB: all pass, count stated
dotnet test Portico.slnx                 # all pass, with 003/004 applied
cd tests && npx playwright test --project=harness --project=db   # 0 fail
```
