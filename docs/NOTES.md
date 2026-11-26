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
  session, and TOTP codes can be replayed within their 90-second window because
  there is nowhere to record the last used step.
- **Lockout window.** "10 failures in 15 minutes" needs failure timestamps;
  the schema has only `failed_logins` and `locked_until`. The window is counted
  from the account's `auth.staff.*_failed` audit rows, which only holds if audit
  rows are immutable (previous point).
