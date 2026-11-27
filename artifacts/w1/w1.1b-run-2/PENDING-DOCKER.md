# W1.1b rework (sme-database REJECT list): what ran, what is written and NOT run (Docker down)

Branch `w1.1b`, on top of the merge of `integration/c6` (W1.1a fdb5069, registration guard, W4.1, W7 009).

## Ran, with evidence
- `dotnet build Portico.slnx`: 0 errors. `tests/db/sessions-010.spec.ts` is new, see the next section.
- Docker-free .NET tests: `ArchitectureTests` (3) + `AuthRateLimiterUnitTests` (14): 17/17 green.
- Harness `contract.spec.ts` + `authz-matrix.spec.ts` on the merged `api/openapi.yaml`: 15/15 green
  (the merge left two `schemas:` blocks and two `Error` schemas; one closed-enum `Error` now covers W4's codes).
- `bin/check-registration.sh`: ok on the merged tree.

## Ran WITHOUT Docker: 010 against the real migrations in PGlite (in-process Postgres)
`tests/db/sessions-010.spec.ts` (in the harness `db` project, so CI runs it): 8 behaviours as portico_app and portico_definer with real rows:
no app writes on the three tables, session_create (context identity, locked refusal, tenant mismatch, audit), token_issue (reviewer floor,
recipient binding, one open token), leaked link refused / invited account binds, contact-email change burns the token, password change kills
sessions, every definer function owned by portico_definer with a pinned search_path and no PUBLIC execute, integrity constraints,
session_revoke_all and replace-on-login. 8/8 green on this tree (`green-1-pglite-smoke-on-f24f426-010.log`);
RED on the previous 010 (66343ea): the app role could still insert into app_session (`red-1-pglite-smoke-on-66343ea-010.log`;
the file is serial, so the first failure stops the rest). PGlite has one connection: no concurrency, and it is not the PostgreSQL 16 suite.

## Written, NOT run (all need PostgreSQL / Testcontainers)
1. `010`: `revoke insert, update, delete on app_session, auth_token, login_attempt from portico_app`; suite checks P1-P3.
   `control_coverage_test.sql`: write expectations on those three tables are "permission denied"; every read assertion kept; count stays 181.
2. `sessions_010_test.sql`: TV1 consumes the token TI5 issued (`h_rv1`) and TI5 asserts `h_ver` is retired.
3. `session_create` refuses a locked or inactive person in both branches (SC3 has 2 new locked cases; SC1 fixture is now unlocked);
   `token_issue('claim_invitation')` needs an active reviewer or admin from the context (TI1: viewer, suspended, foreign-tenant staff).
4. Claim email binding: `claim_token.recipient_email`; `token_consume`, `register_business_account`, `claim_business` (redefined in 010) require
   stored email = current `business.contact_email`, and `claim_business` also = the session account's email; a trigger burns open tokens when
   `contact_email` changes. Tests: TC2 (7 refusals incl. changed and missing recipient), TC3 (trigger), RA2, LK1 (leaked link), .NET ClaimTests x2.
5. Audit rows written inside `token_issue`, `register_business_account`, `session_create`, `session_revoke`, `session_revoke_all`; asserted.
6. Partial unique indexes (one open claim token per business, one open auth token per account+purpose), 64-hex hash checks and `expires_at > created_at`
   checks on the three tables, indexes on `app_session(expires_at)` and `login_attempt(attempted_at)`; tests C1-C4.
7. `session_validate` requires `issued_at >= password_changed_at`; `session_revoke_all`; `session_create(..., replace_hash)`; tests SV9, SR3-SR6, SC4, .NET.
8. Coverage: `tenant_mismatch` for all ten functions (TM), idle refresh (SV10/SV11), `consume=false` and invalid purpose (TC1, TV2), PUBLIC has no EXECUTE (E1),
   S10 includes `app_staff()`, business sign-in lock timeout (.NET).
9. Unknown email makes the same `record_*_login_failure` call (random id) for business and staff.
10. `RequestDb.RollbackAndRestartAsync` drops promoted settings (RestartAsync keeps them).
11. Relaxations need an explicit flag AND the environment: `RateLimit:Auth:AllowDisable`, `DataProtection:AllowEphemeralKeys`,
    `Database:AllowMissingDefinerRole`. Limiter: timer purge, hard key cap with an overflow bucket, citext-style keys.
12. `010_down.sql`: revokes surviving sessions, burns open claim tokens, restores 008's `claim_business`, does not drop `app_staff()`.
13. 010 header: re-running 008 alone wipes 010's grants; the loop is the only supported runner.

## Fixture changes forced by 6 (the hex check and expiry check apply to every suite's fixtures)
- `definer_008_test.sql`: fixture token hashes are md5-derived hex; businesses get contact emails; claim tokens get `recipient_email` when 010 is
  applied (conditional on the column, so the file still runs on 001-008); the orphan token points at a second tenant-B business (one open token per business).
- `control_coverage_test.sql`: `cc_hex()` helper for fixture hashes; W1 inserts a consumed claim token tagged `cc-ins@cc.test`.
- .NET: expired claim tokens are created in the past; session ageing sets `issued_at` too.

## Counts to confirm on the first run (all static)
`definer_008` 105 (unchanged), `sessions_010` 121, `control_coverage` 181 (unchanged), `write_split_009` 77.

## Order to verify when Docker is back
1. `./setup.sh` (all suites + rollback_008 + rollback_009).
2. RED first for 010: `sessions_010_test.sql` on a database migrated through 009 only.
3. `dotnet test Portico.slnx`.
4. `db/tests/mutation_gate.sh` (gate v2): `--only-policy` for 008's and 010's definer policies, `--only-function` for the 23 functions,
   `--only-table` for the tables they touch; expect 0 survived, 0 inert, 0 infra.

## Still not done
Staff two-phase Argon2 and the exact-20 assertion; staff lock-timeout audit; staff claim-invite endpoint and mailer; the gate run.
Deferred (hosting): ForwardedHeaders known proxies, IPv6 /64 keying, retention jobs for `login_attempt` and `app_session`.
