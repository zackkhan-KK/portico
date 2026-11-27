# W1.1b checkpoint: what ran, what is written and NOT run (Docker down)

Branch `w1.1b` (stacked on 9684c6a, with the W1.1a pre-merge commit fdb5069 merged in).

## Ran, with evidence
- `dotnet build Portico.slnx`: 0 errors, 0 warnings.
- Docker-free .NET tests: `ArchitectureTests` (3) and `AuthRateLimiterUnitTests` (9): 12/12 green.
  Architecture guard RED shown: `red-2-architecture-guard.log` (a file naming `set_config('app.actor_type'` fails it).
- Harness: `contract.spec.ts` (7) and `authz-matrix.spec.ts` (8): 15/15 green. Contract RED against the old
  openapi.yaml: `red-1-contract-spec-on-old-openapi.log` (7 of 7 failed).
- `bin/check-registration.sh`: ok (sessions_010 is registered in setup.sh, CI and bin/status.sh).

## Written, NOT run (every one needs PostgreSQL / Testcontainers)
- `db/migrations/010_sessions_tokens.sql` (never applied anywhere), `db/rollback/010_down.sql`.
- `db/tests/sessions_010_test.sql`: registered with a STATIC count of 65 (33 asserts + 32 loop iterations); confirm on first run.
- `db/tests/definer_008_test.sql` updated for 010's functions, grants and policies (S1 list of 21, S5 matrix, S4c policy set of 31); still 105.
- `db/tests/rollback_008_check.sh` now applies every later down file first.
- .NET: `BusinessAuthTests`, `ClaimTests`, `StaffSessionTests`, `AuthRateLimiterHttpTests`, `StartupGuardTests` (rewritten),
  `StaffAuthLockTimeoutTests` / `StaffAuthConcurrencyTests` (tolerance now counts slow attempts), `StaffAuthRejectionTests` (from fdb5069).

## To verify when Docker is back, in this order
1. `./setup.sh`  (8 suites + rollback): expect definer_008 105, sessions_010 65 (fix the count if it differs).
2. RED first, for 010: apply 001-009 only and run `sessions_010_test.sql`; every function check must fail (functions absent).
3. `dotnet test Portico.slnx`.
4. `db/tests/mutation_gate.sh` with `--only-policy` for the 31 definer policies, `--only-function` for the 21 functions,
   `--only-table` for app_session, auth_token, business_account, claim_token, business, staff_user, audit_event,
   login_attempt, submission, submission_document, upload_intent, form_definition, tenant.
   Expect 0 survived, 0 inert, 0 infra. The 010 policies are walled by W1/W2/W3 in sessions_010_test.sql.

## Not done in this checkpoint
- Staff login and `/mfa/verify` still hash under the per-account lock (the business login does not). Restructuring them
  needs the burst tests running; then restore the exact 20 'locked' assertion.
- Auditing STAFF lock timeouts (business login audits them: reason `lock_timeout`).
- The harness flow-2 claim spec path (needs the UI/mailer); the matrix rows for the new operations exist.
- Staff `claim-invite` endpoint (token_issue exists in 010; no endpoint, no mailer).
- Gate run for 010, and the policy sweep in 008 (refused by the permission layer; 008 raises instead).
