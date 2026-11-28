# Portico — W0 foundation

The database layer of the Lake Forest build, verified against PostgreSQL 16.
Everything here applies clean from an empty database and the isolation tests pass.

## What this is, and what it is not

**Is:** the schema, row-level security, the tenant resolver, Lake Forest's two
form definitions as data, and a test suite that proves tenant and account
isolation at the database layer.

**Is not:** the application. No ASP.NET Core project, no API, no UI. That is
what Claude Code builds next, on top of a foundation that is already proven
rather than one it has to invent while also writing endpoints.

This was deliberate. The schema and the isolation rules are the part that is
expensive to get wrong and cheap to verify now.

## Run it

Needs PostgreSQL 16 and `psql` on PATH.

```bash
./setup.sh
```

That creates the database, applies both migrations, seeds Lake Forest, and runs
the ten isolation tests in a separate `portico_test` database. The script exits
non-zero unless all ten print `pass`. Connection comes from the standard `PG*`
variables; that connection is the privileged one used for migrations.

Set `PORTICO_APP_PASSWORD` to also let `portico_app` log in (it is created
`NOLOGIN`), which the API needs.

## The application (W0 skeleton)

.NET 10 (LTS). `src/Portico.Api`, `tests/Portico.Api.Tests`.

```bash
ConnectionStrings__App="Host=...;Database=portico;Username=portico_app;Password=..." \
  dotnet run --project src/Portico.Api
dotnet test        # needs Docker: spins up postgres:16 via Testcontainers
```

- The API connects **only** as `portico_app` and refuses to boot if that role is
  SUPERUSER or BYPASSRLS, directly or by membership.
- The tenant is the first label of the host (`lakeforest.portico.app`). Locally,
  `https://lakeforest.localhost:<port>`. Session cookies are `__Host-`, so HTTPS only.
- Outside Development, `DataProtection:KeysPath` must point at a persistent,
  shared directory (it encrypts session cookies and TOTP secrets).
- Pipeline and rules: `src/Portico.Api/Program.cs` header, then
  `Infrastructure/Session/SessionContextMiddleware.cs`.

### A forgotten business password (gap 25), and why a real mailer comes first

A `staff_admin` presses "Send a reset link" on a business with an owner account; the owner opens the link (valid once, for an hour),
chooses a new password, and is signed out everywhere. Design: `docs/design/gap25-business-password-reset.md`; pages:
`docs/design/surface-password-reset.md`; migration `014_password_reset.sql` (rollback `db/rollback/014_down.sql`).

**The only mailer today writes each message to a file outbox (`Mail:OutboxPath`). A reset link in that file lets whoever can read it take over
the owner's account.** The files are mode 0600 in a 0700 directory owned by the app user and are swept after 24 hours (the link itself dies after
one hour), but that is a hygiene measure, not a delivery: **a real mailer (PILOT-READINESS gap 12) is required before real owners are sent reset
links.** Until then use it only with accounts you own. A real mailer implements `SendAsync(PasswordResetMessage, ...)` on `IClaimMailer`; an
implementation that does not fails closed (the request is a 500 and nothing is stored).

**Integration notes for this slice (gap 25, branch `w1.3-reset`):**
- `db/rollback/990_before_014.sql` is the 990 of THIS lineage (2d5c0a9a) byte for byte. **At the integration merge, refresh it from the integrated
  `db/migrations/990_role_grants.sql` minus the one `reset_business_password(uuid,text,text)` line**, in the same commit as the merge (its header says so).
  `db/tests/rollback_014_check.sh` applies it to restore the pre-014 pins and compares snapshots, so a stale copy fails that check at integration.
- `db/rollback/014_down.sql` restores 010's `token_issue` and `token_consume` bodies verbatim. If 011 to 013 (or a later migration) replace either
  function, 014 must be re-based on the replacement and the down file's bodies refreshed the same way; the rollback check compares function BODIES, so it will say so.
- `reset_business_password` takes the SAME advisory lock as `begin_business_login` (keyed `business:{tenant}:{lower(email)}`), before the account row lock, so a sign-in and a
  reset of one account take turns; do not take the two in the other order anywhere. The function has five arguments (the last two are the owner's ip and user agent for the audit rows);
  a database that applied 014's first, three-argument build has it dropped by 014.
- `014` creates `auth_token_account_purpose_created_idx`. On a populated database create it `CONCURRENTLY` by hand first (the migration's header has the statement); the migration's
  `CREATE INDEX IF NOT EXISTS` is then a no-op. The one-hour CHECK is added `NOT VALID` and validated behind a count of offending rows; 014 refuses, naming the count, if there are any.
- `db/tests/rollback_014_check.sh` diffs `990_before_014.sql` against `990_role_grants.sql` minus the reset pin on every run, and asserts that `014_down` leaves no open reset link;
  `db/tests/rollback_014_deficient_check.sh` (CI) proves both assertions can go red.
- The password limits are shared constants, not restated: `BusinessAuthEndpoints.MinNewPasswordLength` (12) and `MaxPasswordLength` (1,024), used by claim,
  sign-in and the reset.
- No page is built here (`Pages/` is not on this lineage): `artifacts/w1/w1.3/PAGES-TODO.md` lists the four pages (W1.3b) and the endpoint each calls.
- The test-order switch on this lineage is `PORTICO_TEST_ORDER=reverse` (`ReversibleTestFramework`); the w3.2 lineage's `PORTICO_TEST_CLASS_ORDER` is not on this tree.

## Layout

```
db/migrations/001_schema.sql   tables, indexes, constraints, updated_at trigger
db/migrations/002_rls.sql      row-level security, app role, tenant resolver
db/seed/001_lakeforest.sql     the Lake Forest tenant and its two forms
db/seed/000_test_fixture.sql   fixture for the isolation tests only
db/tests/isolation_test.sql    ten assertions, each fails loudly
api/openapi.yaml               the API contract the app implements
docs/BUILD-CONTRACT.md         the full build contract (NOT PRESENT in this folder)
docs/NOTES.md                  what was found while building this
```

## The two rules that matter

**1. Every request sets its session context before touching data.**

```sql
select set_config('app.tenant_id',  $1, true);   -- from the verified session
select set_config('app.actor_type', $2, true);   -- 'staff' or 'business'
select set_config('app.account_id', $3, true);   -- business actors only
```

From the session. Never from a header, a query parameter or a request body.
The application connects as `portico_app`, which has no `BYPASSRLS`.
Migrations run as a separate privileged role.

Resolving which tenant a request belongs to happens before that context exists,
so use `resolve_tenant(slug)`. It is `security definer` and exposes only id,
slug, name and branding.

**2. Nothing city-specific goes in application code.**

Lake Forest lives in three places and nowhere else: the `tenant` row, the
`form_definition` rows, and `db/seed/001_lakeforest.sql`. No conditionals on a
tenant slug, no Lake Forest strings in components, no hardcoded field lists.
Both forms render and validate from `form_definition.schema`, which is why
adding the City's announced SBDC programme later is configuration rather than
a development project.

That discipline is the whole difference between a product and a one-off.

## Next

Open this folder in VS Code, start Claude Code, and give it the W0 prompt in
`docs/BUILD-CONTRACT.md`. The schema is settled, so it builds the ASP.NET Core
application against a fixed contract instead of designing and implementing at
the same time.
