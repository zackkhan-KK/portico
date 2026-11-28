# Portico test harness

Self-contained npm package. Owns `tests/` and `.github/workflows/portico-tests.yml`, nothing else.

```bash
cd tests
npm ci && npx playwright install chromium
npm run typecheck
npm test                          # everything; app specs skip until the app exists
npm run test:harness              # runs today: contrast, axe gate, matrix completeness, seed generator
npm run test:db                   # runs today: migrations + 8,000-record seed (in-process Postgres)
npm run waiting                   # which specs wait on which workstream
npm run seed:lakeforest           # writes tests/.generated/lakeforest-synthetic.sql
```

## Projects

| Project | What | Needs |
|---|---|---|
| `harness` | WCAG contrast over Portico colours; axe gate self-test; authz matrix vs `api/openapi.yaml`; seed generator; TOTP | nothing |
| `db` | Real migrations + Lake Forest seed + synthetic dataset in PGlite; RLS checks. The psql suites in `db/tests/` run in CI job `postgres16`, not here (OPEN-ISSUES #17) | nothing |
| `authz` | Every role against every operation (17 × 8), exact statuses, error envelope, no leaked internals | the API |
| `e2e` | The six demo flows + a public-page a11y sweep (keyboard, reflow) | the app |

## Accessibility gate (blocking)

`fixtures/test.ts` runs axe (WCAG 2.0/2.1/2.2 A+AA) on the final page of **every** browser test; specs also call `a11y('label')` at intermediate states. Any `serious` or `critical` violation fails the test. Minor/moderate are recorded as `a11y-advisory` annotations. `fixtures/a11y.ts` is the only place axe is configured; a harness test fails the build if any spec disables rules, excludes regions, or uses `AxeBuilder` directly.

## Skipped until the surface exists

Each spec declares the surfaces it needs (`e2e/flows.ts`). A surface is probed live (API route answers something other than 404/405/501; page renders a non-"not found" `h1`; env configured). Missing → skipped with the owning workstream named. A 5xx counts as present, so a broken surface fails rather than skips.

`PORTICO_STRICT_SURFACES=1` turns every skip into a failure. CI does not set it: it serves the app itself (`bin/serve-app.sh`) and runs in ledger mode, where the skipped set must equal `expected-skips.json` exactly (`npm run skips:check`). A test that regresses into skipping fails; a test that starts passing while still listed fails too, so the ledger shrinks as surfaces land. `npm run skips:write -- test-results/results.json` re-measures it (run it under CI conditions: app served, no accounts, no mail sink). When the ledger is empty, strict runs everywhere.

## Provisioning the accounts the specs sign in with

`tests/E2eProvision` writes the staff and business accounts (with the app's own password hasher and TOTP service, so the app accepts them
by construction) and the fixture rows, and the JSON that `PORTICO_TEST_ACCOUNTS` names. Against an app served by `bin/serve-app.sh`:

    PORTICO_E2E_DB="Host=127.0.0.1;Port=5432;Database=<the database serve-app.sh printed>;Username=<superuser>;Password=..." \
      dotnet run --project tests/E2eProvision -- --keys <serve work dir>/keys --port <app port> --out <accounts.json>

It refuses unless the server is on this machine and the database carries the marker comment `portico:e2e-throwaway`, which only whoever
CREATES a throwaway database puts there (`setup.sh` for `portico_e2e` or with `PORTICO_THROWAWAY=1`, `bin/serve-app.sh` for the database
it serves). No variable set when the tool runs can stand in for it. `--keys` must be the directory the app was given as
`DataProtection:KeysPath` (serve-app.sh: `<work dir>/keys`), because the TOTP secrets are protected with that key ring. For a local run
with its own app, `tests/scripts/e2e-local.sh` does all of this.

Every script that creates or drops databases, or sets role passwords, from `PG*` applies one rule (`bin/throwaway-guard.sh`): `bin/serve-app.sh`, `setup.sh`, `db/tests/mutation_gate.sh` (and so `mutation-ledger-red.sh`),
`bin/mark-throwaway-cluster.sh`, and the database sections of `bin/status.sh` (skipped, not stopped, when the rule fails).

**The marker is the control; the loopback check is a convenience.** A port-forward (`ssh -L`, a Docker published port, a Kubernetes port-forward) makes `127.0.0.1` a remote server, and nothing on the client side can see that.
What stops these scripts from touching a server that holds real data is that the cluster carries the marker `portico:e2e-throwaway-cluster` (the comment on its `postgres` database), and that the SANCTIONED way to set it,
`bin/mark-throwaway-cluster.sh`, refuses a cluster that is not fresh: a database besides `postgres` and the templates, a user object, schema or function in `postgres`, an extension other than `plpgsql`, or a role other than
the bootstrap superuser and the `pg_*` roles. A server somebody has used is not marked by it. **This guards against mistakes, not against a person:** anyone with superuser rights can run `comment on database postgres is '...'`
by hand and defeat it, by design, and nothing here can tell a throwaway from a used server if the person marking it says otherwise. Run the helper once, on a server you just started to be thrown away:
`PGHOST=127.0.0.1 PGPORT=... PGUSER=postgres PGPASSWORD=... bin/mark-throwaway-cluster.sh` (re-running it on a marked cluster is harmless). CI marks each job's own postgres service in its own step.
`setup.sh` therefore no longer runs on a developer's own Postgres that has other databases: use a throwaway container. `bin/dev-up.sh` never marks (see its header for the one command on its fresh volume).

**The database comment is a second, smaller control, with the same model.** Every database these scripts create carries a database comment (`portico:rig-database`, or `portico:e2e-throwaway` from the provisioner), and a script drops
or writes to only a database that carries one. A database whose name fits (`portico`, `portico_foo`) but has no such comment is somebody's, and counts as a database the rig did not make: the drop-capable scripts refuse beside it.
CI creates its databases with `bin/create-rig-database.sh`, never a raw `create database`. **This also guards against mistakes, not against a person:** the database owner can set the comment on any database, so anyone who owns one
can make it droppable. The drop reads existence and comment in one query, refuses on any failure or unexpected answer, and runs as one `psql` session that carries the comment condition itself; a window of a few milliseconds is left
inside that session, and a created database is briefly uncommented between its two statements. Both are stated in the header of `bin/throwaway-guard.sh`.

A marked cluster is checked again when a script is about to DROP databases: `setup.sh`, `db/tests/mutation_gate.sh` and `bin/status.sh` refuse (status.sh skips its database sections) when the cluster holds a database this rig did not
make, that is, one that is not `postgres`, a template, or named `portico`, `portico_*`, `mg_<10-digit epoch>_<pid>_<name>` (the gate's own) or `guard_<name>_<digits>` (the guard proofs'). `bin/serve-app.sh` only creates and
alters, so it prints a warning instead. That check is repeated immediately before EVERY drop in `setup.sh` (its `recreate()` calls `throwaway_drop_database`), not only once at the start.

**A name is not enough to be dropped.** Every database these scripts create carries a database comment (`portico:rig-database`; `bin/serve-app.sh` and `setup.sh` for `portico_e2e` use the provisioner's `portico:e2e-throwaway`), and
`setup.sh`, `bin/status.sh` and the mutation gate drop a database only if it carries one of them (the gate also drops a database of its OWN run prefix whose comment is missing, so a create cut short does not linger). A developer's own
database that happens to be called `portico` or `portico_something` on a marked cluster is therefore REFUSED, with the one command that comments it if it really is disposable. `db/tests/rollback_008_check.sh` and
`rollback_009_check.sh`, which write to a database named on their command line, now apply the same guard (loopback, marked cluster, nothing unexpected beside it, and a database that carries the rig's comment).
`bin/status.sh` prints the guard's reason on its SKIPPED line. The marker helper also refuses a cluster with user types, event triggers, or anything in `template1`.

The loopback part refuses: an unset `PGHOST`, a `PGHOST` or `PGHOSTADDR` that is not `127.0.0.1`, `::1`, `localhost` or one socket directory, any COMMA in either (a host list `/nonexistent,db.example.com` makes libpq try the socket and
then connect to the remote host), a non-loopback `PGHOSTADDR`, `PGSERVICE` or `PGSERVICEFILE`, and a `PGDATABASE` or `GATE_ADMIN_DB` that is a connection string (contains `=`, or starts with `postgres://` or `postgresql://`: libpq takes the
host from it, not from `PGHOST`). No variable overrides the rule.

**Not tested:** a `PGHOST` that is a unix-socket DIRECTORY (`/var/run/postgresql`, `/tmp`, ...) used on its own. The guard accepts one value that starts with `/` and has no comma; the proof (`artifacts/w6/serve-guard/`) ran 127.0.0.1,
this machine's LAN address and the host-list cases only, because a Postgres socket cannot be reached through a bind mount from Docker Desktop on macOS. The path is the same `case` branch as the tested ones, but no run exercised it.

## Environment

| Variable | Used for |
|---|---|
| `PORTICO_BASE_URL` | lakeforest tenant origin (default `http://localhost:8080`) |
| `PORTICO_WEB_SERVER_CMD` | if set, Playwright starts the app |
| `PORTICO_TEST_ACCOUNTS` | path to test-accounts JSON; shape in `fixtures/accounts.ts` |
| `PORTICO_OUTBOX_PATH` | the app's file outbox (`Mail:OutboxPath`): claim invitations are read from it (`lib/outbox.ts`); no mail container |
| `DATABASE_URL` | audit-row and export-count assertions (privileged, read only) |
| `PORTICO_STRICT_SURFACES` | `1` = every skip is a failure (manual `strict` run; CI uses the ledger) |
| `PORTICO_IGNORE_HTTPS_ERRORS` | `1` = accept the self-signed certificate of a locally served app; refused unless the base URL is loopback |

## Synthetic data

`lib/seed/lakeforest.ts` generates 8,000 businesses over two years (every month populated), all business and submission statuses, ~85% migrated/unclaimed, exactly 300 businesses with attachments. Names are built from invented stems, emails/websites use `.example` (RFC 2606), phones use 555-0100–0199. Nothing is scraped and the City's registration list is not used. Deterministic per `--seed`; the SQL is idempotent (`on conflict (id) do nothing`). Status values are read from the fully migrated database (all of `db/migrations/` applied in PGlite, then `pg_constraint`); form fields from the seeded form definitions, so the generator tracks schema changes.

## Changing things

- New API operation → add a row to `authz/matrix.ts` (the harness fails until you do).
- New flow → add it to `e2e/flows.ts` and one spec under `e2e/flows/` that calls `surfaces.require(FLOWS.Fx.surfaces)`.
- UI routes → `e2e/routes.ts` only.
- Open questions for other workstreams → `OPEN-ISSUES.md`.

## Merge checklist: when W2.2 (the public form) lands

The expected-skip ledger was measured on main's app, where the public form does not exist, so the F1, F4 (public half) and F6 specs are listed as skipped. When W2.2 merges:

1. Serve the merged app the way CI does (`bin/serve-app.sh`), run `npx playwright test --project=authz --project=e2e` with `CI=true`, then `npm run skips:write -- test-results/results.json`.
2. Review the diff of `tests/expected-skips.json`. The skip entries for F1, F4 (public half) and F6 must be gone, and `passes` must now contain F1's tenant test (a registration on the other tenant's host), the same-idempotency-key test and the antiforgery-token test, plus the F6 and `public-form-errors` specs.
3. `npm run skips:check` fails on a test that passes without being pinned, so a forgotten re-measure cannot go green. Never edit the ledger by hand.
