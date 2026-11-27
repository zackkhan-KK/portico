# W6 serve-guard round 2 (27 Nov, w6/serve-guard 34a69bb)

| Reviewer | Verdict |
| --- | --- |
| sme-security | **APPROVE**, narrow, at 34a69bb. All 8 round-1 items MET. |
| supervisor reproduction | see the merge commit (two served runs and the gate on the trial merge; containers marked through `docker exec`) |

Proven:
- A comma in PGHOST or PGHOSTADDR is refused first, in the guard and in the mark script.
- ledger-run.sh marks only its own container, and needs a numeric port and a successful wait.
- The mark script refuses a non-fresh cluster.
- PGHOST is required and APPDB is validated.
- guard-proof never binds 0.0.0.0 and uses a random password.
- setup.sh, the mutation gate (before its cleanup trap) and status.sh are guarded.
- CI marks every postgres service before any database work.

## Next W6 pass (serve-guard.2, before the next touch of these scripts)
1. **A connection string in the database name** (security, medium). libpq takes a `PGDATABASE` or `-d` value containing `=`, or starting with `postgres://` or `postgresql://`, as a connection string whose host overrides PGHOST. `status.sh` (psql with no `-d`) and the gate's `GATE_ADMIN_DB` can then operate on another server after the guard passes.
   - Refuse such values in `throwaway_refuse_unless_loopback`.
   - Add `-d postgres` to status.sh.
   - Add a guard-proof case for each.
2. **Unexpected databases on a marked cluster** (security, medium). Freshness is checked only when marking.
   - In the drop-capable scripts (setup.sh, the gate, status.sh), refuse when the cluster holds a database outside `postgres`, the templates and `^(portico|portico_[a-z0-9_]*|mg_[0-9]+_[0-9]+(_.*)?|guard_.*)$`.
   - serve-app.sh warns instead.
   - `bin/dev-up.sh` never marks, so say in its header how to mark its fresh volume.
3. The freshness check also counts user schemas, functions, extensions other than plpgsql, and non-`pg_` roles (security, low).
4. The README stops overclaiming. The helper is the sanctioned path, and a manual `comment on database` defeats the control by design.
5. Normalise committed proof logs: the LAN address becomes `$LAN` and local paths become `<repo>`, as `ci-local.sh --log` does.
