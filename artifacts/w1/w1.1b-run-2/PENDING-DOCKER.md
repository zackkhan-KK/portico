# SUPERSEDED. The Docker run happened; this note is kept only for the record.

The Docker-pending evidence this file described (the 010 SQL suites, `dotnet test`, the mutation gate) was run on
PostgreSQL 16 in `artifacts/w1/w1.1b-run-3/` and `artifacts/w1/w1.1b-run-4/`. Those runs are the evidence.

What remains true of the PGlite smoke (`tests/db/sessions-010.spec.ts`), and is the reason it is NOT evidence of anything
beyond a Docker-free sanity check:
- PGlite is PostgreSQL 17, not 16, and has ONE connection: no concurrency, no second login, no `portico_auth` connection string.
- The spec file was committed after the run that first produced its logs; its red log (`red-1-...-66343ea-010.log`) is serial,
  so only the first failure shows. Run non-serially against 66343ea's 010 (round 2, `run-4/red-5-...`), all 8 behaviours go red.
