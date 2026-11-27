# W3.1 evidence

Code head for these logs: `08516dae9f87eaa7e63b7aeb28771abea0cfba9e` on `w3.1` (this README and the logs are committed on top of it). The first line of
each log is that SHA and the second says "uncommitted non-artifact changes: 0".

| run | result |
|---|---|
| dotnet, default class order (`dotnet-default.log`, `.trx`) | 764 of 764 |
| dotnet, reverse class order (`dotnet-reverse.log`, `.trx`) | 764 of 764 |
| e2e through the rig, staff-queue + business-portal (`../round2/e2e-staff-and-portal.log`, taken at e663a8f) | 57 passed, 1 skipped (the replay-after-logout skip), 1 failed: the staff-queue "retry that fails again puts focus ..." test, a known focus flake (W4.2 accessibility moderate "focus after Try again") that passes alone twice (`../round2/flake-check*.log`) |
| business-portal spec alone (`../round2/portal-2.log`) | 8 of 8: axe at each state, 320 px reflow, the claim link, the whole journey with JavaScript off |

Red first: `../round2/red-business-pages.log` (30 of 30 red, before any page existed). The staff business page and the exports page were written
before their tests (`StaffBusinessExportPagesTests`, 6 of 6 green); that is a departure from red-first and is stated here.

Not run: flow 2 end to end (staff invites, the outbox link, the claim). It needs W1.1c's endpoint, which is not on this branch; an attempt to merge
w1.1c into a throwaway branch conflicted in RequestDb, BusinessAuthEndpoints, SessionContextMiddleware, Program.cs and PorticoFixture (W1.1c sits on a
later W1.1b) and was abandoned. The staff page's invite button is tested with the endpoint stubbed (present and absent); the claim page is tested
end to end with a provisioner-minted token.
