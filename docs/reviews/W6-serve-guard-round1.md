# W6 serve-guard round 1 (27 Nov, w6/serve-guard 6a02830 on c863ee4)

| Reviewer | Verdict |
| --- | --- |
| sme-security | REJECT, narrow (a host-list bypass; ledger-run.sh can mark port 5432 on this machine) |
| supervisor reproduction | see STATUS cycle 22 (an unmarked-cluster refusal check, two served runs, the gate) |

Proven:
- the guard runs before every SQL statement in serve-app.sh;
- a refusal exits from the main shell, so it cannot continue;
- the marker comparison is exact, and any extra output fails closed;
- PGSERVICE, PGSERVICEFILE and a non-loopback PGHOSTADDR are refused, and other libpq variables do not redirect;
- the marker read and later commands share one PG* environment;
- unusual loopback spellings are refused (over-refusing, the safe direction);
- a non-owner role cannot set the marker;
- the CI step marks only its own service container.

One pass. Red first, with each new case added to guard-proof.sh. HEAD-stamped logs from committed scripts.

## Blockers
1. **Host-list bypass** (security F1). The `/*` arm matches `/nonexistent,db.example.com`; libpq then tries the socket, fails, and connects by TCP to the remote host. This also applies to `mark-throwaway-cluster.sh`.
   - Refuse any `PGHOST` or `PGHOSTADDR` containing a comma, as the first arm.
   - Add the guard-proof case `PGHOST=/nonexistent,$LAN`.
2. **ledger-run.sh marks whatever answers** (security F2). An empty `PGPORT` falls back to 5432, and a failed wait loop does not stop the script.
   - Mark through the container: `docker exec "$NAME" psql -U postgres -d postgres -c "comment on database postgres is '...'"`.
   - Fail unless `PGPORT` is numeric and the wait succeeded.
3. **Only mark a fresh cluster** (security F3). `mark-throwaway-cluster.sh` refuses when any database other than `postgres` and the templates exists, or when `postgres` has user tables. The check is skipped only if the marker is already present, so reruns stay idempotent. CI's service and a new container both pass. This is the control that stops someone marking a real cluster.

## Same pass
4. Say in the guard header and README that the loopback check is a convenience and the marker is the control: a port-forward makes 127.0.0.1 remote (security F4).
5. Validate `APPDB` against `^[a-z_][a-z0-9_]{0,62}$` right after the guard (security F5).
6. Require `PGHOST` to be set, so psql and the app cannot reach different clusters through the socket and TCP defaults (security F6).
7. guard-proof.sh: bind the published port to the LAN address only, and use a random password (`openssl rand -hex 16`) (security F7).
8. The same incident pattern remains in `setup.sh`, `bin/status.sh` and `db/tests/mutation_gate.sh`: each creates and drops databases on whatever PG* names (security F8). Source `throwaway-guard.sh` in each, mark CI's postgres16 and mutation services, and confirm that CI and the supervisor's reproduction scripts still pass.
