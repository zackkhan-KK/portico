# W4.2 round 3: final evidence

Final head: `df26be561169cc08db91ac905e45ab8107e318ab`. The first line of every log in this directory, of
`../round3/mutants/*.log` and of `../guard/provision-guard.log` is that SHA, and each says "uncommitted non-artifact changes: 0".
(`../round3/ledger/*` was taken one commit earlier, at a7d3f89, because the ledger it produced is the commit df26be5.)

## dotnet (`dotnet-<order>.log`, `.trx`, `dotnet-<order>-order.txt`)

| class order | total | passed | failed |
|---|---|---|---|
| default | 567 | 567 | 0 |
| reverse | 567 | 567 | 0 |
| shuffle:7 | 567 | 567 | 0 |
| shuffle:2026 | 567 | 567 | 0 |

## Strict e2e + authz over HTTPS (`strict-e2e-authz.log`, `.json`)

`tests/scripts/e2e-local.sh --project=e2e --project=authz`, `PORTICO_STRICT_SURFACES=1`, `https://lakeforest.localhost:7463`, own Postgres
16.15 on 127.0.0.1:55473, database `portico_e2e`. **174 passed, 117 failed, 1 skipped, 1 did not run** (strict: a missing surface fails).

| project / spec | passed | failed |
|---|---|---|
| authz matrix | 85 | 92 |
| e2e staff-queue (W4.2) | 50 | 0 |
| e2e shell | 5 | 0 |
| e2e F3 staff review | 4 | 0 |
| e2e F4 second form type | 3 | 0 |
| e2e public-form-errors | 8 | 0 |
| e2e a11y-sweep | 9 | 6 |
| e2e F1 public registration | 6 | 5 |
| e2e F2 claim and update | 0 | 5 |
| e2e F5 full export | 0 | 2 |
| e2e F6 screen reader | 4 | 7 |

The 1 skipped is W4.2's own replay-old-cookie-after-logout test (a ledgered skip, waits on W1.1b). The 1 "did not run" is the test that
depends on it.

### Every red row, its owner and the missing thing

No row is red for a reason in W4.2's code. All 117 are a route or page that is not on this branch, plus one rig gap that is mine.

| red | count | missing | owner |
|---|---|---|---|
| authz `POST /api/auth/business/login`, `claim/verify`, `claim/complete`, `GET /api/business/me`, `GET /api/business/records/{id}`, `PATCH /api/business/records/{id}`, `GET /api/business/submissions`, 8 roles each | 56 | `/api/business/*` and `/api/auth/business/*` | W1.1b (routes), W3.1 (records and submissions) |
| authz business_owner and business_other on every other route (13 routes x 2) | 26 | the business login they sign in through | W1.1b |
| authz `POST /api/staff/businesses/{id}/claim-invite` (5 roles, strict) | 5 | the claim-invite endpoint | W1.1c |
| authz `POST /api/staff/exports` (5 roles, strict) | 5 | the exports endpoint | W5 |
| a11y-sweep business sign-in and claim landing | 6 | `/account/sign-in`, `/account/claim` | W1.1b / W3.1 |
| F2 claim and update | 5 | business portal, claim, invite surfaces | W1.1b, W1.1c, W3.1 |
| F5 full export | 2 | `/staff/exports` | W5 |
| F1 with an attachment (4), F6 screen reader (7) | 11 | the public form has no file input | W2.2 (not merged into this branch) |
| F1 "a registration posted on the OTHER tenant's host" | 1 | my local rig does not load `tests/fixtures/serve-othercity.sql`, so "Form not found" on othercity. It passes in the CI-style run (below), where `bin/serve-app.sh` loads it. | W4.2 (rig); not a product failure |

**Business-actor rows on W4.2's staff endpoints are UNPROVEN.** Until W1.1b merges, a business session cannot be created, so "a business
session gets 401 on `/api/staff/*`" is asserted by the matrix but has never run against a real business cookie, anywhere. (An earlier
version of this paragraph said the dotnet suite covers it; it does not on this branch, so that sentence is removed. W3.1's
`BusinessRecordsTests` is the first dotnet test that signs a business in and calls a staff route; it lands with W3.1.) Do not read the green
authz rows as covering the business actor.

## CI-equivalent run: served ledger mode with provisioned accounts (`../round3/ledger/`)

This is what CI does, on a developer machine. **Exact command** (from the repository root, with a Postgres 16 superuser in `PG*`):

```
APPDB=w42_ledger bin/serve-app.sh "$PWD" 7466 /tmp/w42-serve &           # serves this checkout over HTTPS; marks its database a throwaway
PORTICO_E2E_DB="Host=$PGHOST;Port=$PGPORT;Database=w42_ledger;Username=$PGUSER;Password=$PGPASSWORD" \
  dotnet run --project tests/E2eProvision -- --keys /tmp/w42-serve/keys --port 7466 --out /tmp/w42-serve/accounts.json
cd tests && CI=true PORTICO_BASE_URL=https://lakeforest.localhost:7466 PORTICO_IGNORE_HTTPS_ERRORS=1 \
  PORTICO_TEST_ACCOUNTS=/tmp/w42-serve/accounts.json DATABASE_URL=postgresql://$PGUSER:$PGPASSWORD@$PGHOST:$PGPORT/w42_ledger \
  PORTICO_OUTBOX_PATH=/tmp/w42-serve/outbox npx playwright test --project=authz --project=e2e
npm run skips:write -- test-results/results.json && npm run skips:check -- test-results/results.json
```

The script that ran it is reproduced in `../round3/ledger/` (`serve.log`, `provision.log`, `run.log`, `results.json`, `skips-check.log`,
`ledger-diff-summary.txt`). The workflow's "Provision test accounts" step runs the same `dotnet run` line, with no `vars.*` switch.

Result: **175 passed, 118 skipped, 0 failed.** `skips:check`: the skipped set equals the ledger, every pass is pinned and still passes.

Ledger diff against main's (173 skips, 40 passes), reviewed:
* 62 skips removed, all now passes: 54 authz rows, 3 a11y-sweep, 4 F3, 1 F4 (the F4 review half).
* 135 passes pinned: 72 authz, 50 staff-queue, 5 shell, 4 F3, 3 a11y-sweep, 1 F4. 0 pinned passes lost.
* **No skip waits on `env:accounts` any more.** 38 skips changed reason from `env:accounts` to the route they really wait on (business
  login 24, claim-invite 3, exports 3, F2 6, F5 2). 7 skips added: 6 are the business_owner and business_other rows of three authz operations on
  W4.2's own staff routes (`GET /api/staff/forms`, the document download, and `POST /api/auth/staff/logout`), each waiting on
  `POST /api/auth/business/login` (W1.1b); the seventh is W4.2's replay-after-logout skip (waits on `api:staff-session-revocation`, W1.1b).
  (The unbuilt claim-invite and exports rows were already skips on main; they only changed reason, as counted above.)
* Remaining skips and why: 38 `POST /api/auth/business/login` (W1.1b), 11 `ui:attachments` (W2.2), 8 each of `claim/verify`,
  `claim/complete`, `GET /api/business/me`, `GET /api/business/records/{id}`, `PATCH /api/business/records/{id}`,
  `GET /api/business/submissions` (W1.1b / W3.1), the F2 and a11y business-portal pages (W3.1), `ui:staff-exports` (W5), claim-invite
  (W1.1c), session revocation (W1.1b).

A first ledger run at b024bac was discarded: another worktree's `pkill` took its app down mid-run (18 failed, 223 skipped). It is
not counted and its logs were overwritten.

## Mutation proofs at the final head (`../round3/mutants/`)

Every log: SHA, "uncommitted ... BEFORE the mutant was applied: 0", the exact edit, the tests run, and the real test output with the
`Assert` text. Server mutants run `dotnet test`; JS mutants run the staff-queue spec through the rig.

| mutant | caught by | assert text |
|---|---|---|
| RLS: `submission_document_select ... using (true)` | A_foreign_document_under_its_own_foreign_submission_is_404_and_never_opened | Expected NotFound, Actual OK |
| s1 scan gate removed | A_file_that_is_not_clean_is_refused_with_409_and_is_never_opened (3 rows) and one more | Expected 0, Actual 1 |
| s2 submission scope removed | Another_tenants_document_and_a_document_of_another_submission_are_404 | Expected NotFound, Actual OK |
| s3 key guard removed | A_storage_key_that_is_not_a_plain_relative_key_is_never_passed_to_storage | Expected NotFound, Actual OK |
| s4 recheck removed | A_file_the_scanner_condemns_while_it_is_being_opened_is_not_sent | Expected Conflict, Actual OK |
| s5 refusal not audited | refusal tests | Collections differ |
| s6 recheck refusal not audited | same recheck test | Collections differ |
| s7 download not audited | If_the_audit_insert_fails_no_byte_of_the_file_is_sent, and one more | Expected InternalServerError, Actual OK |
| s8 refusal records no status | the refusal-status tests | Expected "infected", Actual null |
| s9 raw filename in JSON | StaffSubmissionsTests and the new filename test | Assert.False() Failure, Actual True |
| s10 cross-site reads counted against the quota | A_read_that_does_not_come_from_this_origin_is_refused_and_never_counts_toward_the_ceiling | Expected Forbidden |
| s11 logout origin not checked | A_logout_that_does_not_come_from_this_origin_is_refused_and_the_session_stays | Expected Forbidden, Actual NoContent |
| s12 list label from its own SQL | the label-sync theory | Strings differ |
| s13 sign-out ring in the error colour | The_sign_out_alerts_focus_ring_clears_3_to_1_on_the_header_it_sits_in | the test's own message (ratio below 3:1) |
| JS focus row 0 on "Show more" | sixty applications page as fifty then the rest | toBeFocused failed |
| JS stale answer: abort AND check removed | fast filter change beats a slow earlier answer | audited read of the slow answer was not 0 |
| JS stale answer: abort alone removed | same | same |
| JS announce timer not cancelled | two quick announcements | toHaveText Expected "" |
| **JS stale answer: the stale CHECK alone removed** | **NOT caught: 1 passed** | see below |

**One mutant survives, and it is named, not hidden.** With only the stale *check* (`if (request !== listRequest) return`) removed, the
slow answer cannot arrive at all, because `abort()` has already cancelled that request, so the check is unreachable. The two guards are
redundant for this test, which is why removing both or the abort fails and removing the check alone does not. The check still matters
for an answer that is already in flight when the abort lands. I could not drive that window deterministically from Playwright, so it is
defence in depth that no test pins.

## Provisioner guard (`../guard/provision-guard.log`)

Refuses another machine, a database with no `portico:e2e-throwaway` marker (also with the old `PORTICO_E2E_CONFIRM=1` set: a variable
cannot stand in), and a missing `PORTICO_E2E_DB`; accepts `portico_e2e` (marked by `setup.sh`) and a database `bin/serve-app.sh` made.

## Red then green, by item (round 3)

Red logs (new tests against the pre-change front end or server): `../round3/red-ui-round3.log`, `red-ui-round3-once.log`,
`red-ui-round3-twice.log`, `red-server-round3.log`, `red-server-round3-docs.log`.

**What is the green evidence.** The final, authoritative green runs are THIS directory's: `dotnet-*.log` (567 of 567 in four orders),
`strict-e2e-authz.log` (staff-queue 50 of 50 in the full strict run) and `../round3/ledger/` (175 passed, 118 skipped, 0 failed, `skips:check`
green). The `../round3/green-ui-round3-*.log`, `green-server-round3-a.log`, `green-ui-round3-signout.log` and similar are DEVELOPMENT runs
taken while the fixes were being written, at earlier commits and with partial filters; they show a fix going green, not the state of the final
head, and must not be read as the final result.
