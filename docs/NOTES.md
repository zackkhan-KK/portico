# Build notes

Three things worth knowing, two of which were found by running the tests
rather than by reading the code.

## 1. `portico_app` had no schema usage grant

The first test run failed with `permission denied for schema public`. The app
role could be granted table privileges and still not use the schema containing
them. Fixed in `002_rls.sql`. This would have surfaced on the first real query.

## 2. Tenant resolution deadlocks against its own RLS

`tenant` is under row-level security with `id = app_tenant()`. But the
application has to look up a tenant by host or slug *before* it can set
`app.tenant_id`. So the lookup returns nothing and the whole request fails.

Fixed with `resolve_tenant(slug)`, a `security definer` function that exposes
only id, slug, name and branding — all public-facing values. `revoke all from
public` and an explicit grant to `portico_app` keep it from being a hole.

Worth flagging to whoever builds the middleware: this is the one query that
legitimately runs outside tenant context.

## 3. `create role` is cluster-wide, not per-database

`002_rls.sql` originally failed on a second database with
`role "portico_app" already exists`, which would have broken staging the first
time it was provisioned beside dev. Now wrapped in an idempotent `do` block.

## Decisions carried from the build contract

- `business_account` is separate from `business`. An account is a login, a
  business is a record. Collapsing them makes the 8,000-record migration
  impossible, because you cannot issue passwords to 8,000 businesses. Migrated
  records carry `account_id = null` and `source = 'migration'`, and a business
  claims its record later through `claim_token`.
- `submission.form_version` is denormalised on purpose. A form that changes in
  2027 must not retroactively invalidate records collected in 2026.
- `submission_document.storage_key` is unique and random. Never derived from
  the uploaded filename; `filename` is kept for display only.
- `business.updated_at` is maintained by trigger so no application path can
  forget it.
- No soft-delete columns. Retention is tenant config plus an explicit job,
  decided once rather than scattered across every query.

## Not done here

No ASP.NET Core project, because .NET was not available in the environment
this was built in and shipping C# that has never been compiled would be worse
than shipping none. The schema, RLS and form definitions are stack-independent
and all of it is verified.

## 4. The isolation tests did not pass as shipped (fixed in `setup.sh`)

`setup.sh` loaded the Lake Forest seed and then the test fixture into the same
database. The fixture inserts `('lakeforest'),('othercity')` in one statement,
so the duplicate `lakeforest` aborted the statement and `othercity` was never
created. The fixture ran without `ON_ERROR_STOP` and the test step ended in
`| grep ... || true`, so the script exited 0 with test 2 failing.

Fix, with no change to migrations, RLS or fixtures: the isolation tests run in
their own database (`${DB}_test`, migrations plus fixture only), every step
runs with `ON_ERROR_STOP`, and `setup.sh` exits non-zero unless exactly ten
assertions pass.

## 5. Found while building the W0 application (not changed; needs a decision)

Verified against a live database with a rolled-back probe, not inferred:

- **The "staff-only" tables are tenant-scoped, not staff-scoped.** `002_rls.sql`
  gives `staff_user`, `business_account`, `submission_note`, `audit_event`,
  `claim_token`, `export_job` and the outreach tables `using (tenant_id = app_tenant())`
  with no actor check. With `app.actor_type = 'business'`, a business actor reads
  every staff row (including `password_hash` and `mfa_secret`), every other
  business account's email, and internal `submission_note` bodies on other
  businesses' submissions. The ten isolation tests do not cover these tables.
  The W0 skeleton never issues a business session, so nothing is exposed yet;
  the business-portal workstream would expose it.
- **`portico_app` can UPDATE and DELETE `audit_event`.** Audit rows are mutable by
  the application role.
- **`portico_app` is `NOLOGIN`.** The app must connect as it, so every
  environment needs a provisioning step (`setup.sh` does it with
  `PORTICO_APP_PASSWORD`).
- **No session store or security stamp.** Staff sessions are data-protected
  cookies. Suspension and role changes apply immediately (the middleware re-reads
  `staff_user` every request), but a password reset cannot revoke an existing
  session.
- **A TOTP code is one-time (closed; this was listed here as accepted debt, with the reason
  "nowhere to record the last used step", which had been false since
  `staff_user.mfa_last_used_step` arrived in 008).** `TotpService.TryVerify` reports the 30 s
  step a code matched. Sign-in runs on `portico_auth`, which holds no table privilege (010), so
  the step is spent by ONE definer function, `consume_staff_mfa_step` (migration 015, owned by
  `portico_definer`, pinned for `portico_auth` only): it asserts the session tenant, takes the
  staff row `FOR UPDATE` (3 s `lock_timeout`), refuses any step at or below
  `mfa_last_used_step`, and otherwise stores it. `StaffAuthEndpoints.VerifyAsync` spends the
  step after the code verifies and BEFORE the success is recorded, the request becomes the staff
  actor, or `session_create` runs; the outcome switch is exhaustive (`UnreachableException`
  otherwise). A replay is the same 401 `invalid_code` as a wrong code, audited `auth.mfa_failed`
  with reason `replayed_code`, and counted towards the lockout. A contended row (55P03) is the
  same 401, rolled back so the code is NOT spent, audited with reason `lock_timeout`.
  Consequences worth knowing: a second sign-in inside the same 30 s needs the next code; a code
  from the step AFTER the current one (accepted by the +/-1 skew) spends that step, so the code
  for the current step is refused until the clock reaches it; a genuine double-submit of one code
  counts as one failed login; the stored step is not cleared when a secret is re-enrolled (the
  first code under the new secret may wait up to 30 s).
  **Accepted: a timing oracle on the lock timeout.** A request that waits out the 3 s
  `lock_timeout` takes at least 3 s, against milliseconds for any other answer. That tells a
  caller that the staff row was locked at that moment, and nothing more: it needs a valid
  password (the pending credential) and a code that already verifies, so it only confirms a code
  the attacker already holds. It does not reveal whether a code is right, spent or wrong, and the
  response body and headers are identical. Accepted by the security review of totp-replay.2.
  Proof: `StaffMfaReplayTests`, `StaffMfaStepTests`, `db/tests/staff_mfa_step_015_test.sql`, and the
  mutants in `artifacts/w4/totp-replay/final/mutants/` (the first, direct-table form) and
  `artifacts/w4/totp-replay-on-010/final/mutants/` (the function form).
- **Lockout window.** "10 failures in 15 minutes" needs failure timestamps;
  the schema has only `failed_logins` and `locked_until`. The window is counted
  from the account's `auth.staff.*_failed` audit rows, which only holds if audit
  rows are immutable (previous point).

## 6. Untested controls, accepted as debt (26 Nov, mutation gate baseline)

`db/tests/mutation_gate.sh` neuters each RLS policy, each security-definer function, and RLS on each table,
then runs every registered suite. On main (gate sha256 3ea0ac39, run `artifacts/mutation/20261126T225242Z-f64f7e8/`),
these mutants SURVIVE. You can turn the control off and every suite stays green:

| Control | Mutants surviving |
| --- | --- |
| `contact_segment.staff_only` and RLS on `contact_segment` | 2 |
| `export_job.staff_only` and RLS on `export_job` | 2 |
| `outreach_message.staff_only` and RLS on `outreach_message` | 2 |
| `outreach_recipient.staff_only` and RLS on `outreach_recipient` | 2 |

8 mutants in total, all on post-v1 surfaces: segments, export jobs and outreach. All are cut from the Dec 8 scope.

A green suite says nothing about these four tables. Their tenant isolation is asserted by policy text only, and
no test would notice its loss. Do not build on these tables until a suite kills all 8 mutants. Re-run the gate to
confirm the count before relying on this note.

The other survivors on the baseline are assigned, not deferred:
- W7 owns `app_session`, `auth_token`, `login_attempt`, `claim_token`, `submission_document` and `upload_intent`;
- W1's migration 008 owns the security-definer functions.
