#!/bin/sh
# usage: probe-role-clash.sh [suite file [migration 011 file]]      (defaults: db/tests/submit_v2_011_test.sql, db/migrations/011_submit_v2.sql)
# Reproduces the W5.2 finding for db/tests/submit_v2_011_test.sql: the suite's probe role is CLUSTER-wide, so a second database that
# holds a grant to it (another clone mid-run) makes the first database's `drop role` fail. The script builds database A, leaves a grant
# to the OLD shared name in database B, then runs the suite on A.
# EXIT STATUS: 0 only when the suite printed no ERROR and no FAIL and counted at least one pass (the role's name carries the database's name now, so B's grant is a
# different role); 1 when the suite printed an ERROR or a FAIL or counted no passes (red); 2 when the rig itself could not be set up, or sqlsuite.sh failed to
# run the suite at all (a migration that does not apply, no database): that is a broken rig, not a red suite.
# The connection is the standard PG* environment (a superuser on a throwaway server). Run from anywhere.
cd "$(dirname "$0")/../../../.." || exit 2
: "${PGHOST:?set PGHOST, PGPORT, PGUSER and PGPASSWORD (a superuser on a throwaway server)}"
SUITE="${1:-db/tests/submit_v2_011_test.sql}"
MIGRATION="${2:-db/migrations/011_submit_v2.sql}"
[ -f "$SUITE" ] || { echo "no such suite file: $SUITE"; exit 2; }
[ -f "$MIGRATION" ] || { echo "no such migration file: $MIGRATION"; exit 2; }
N="$$"
A="w24_probe_a_$N"; B="w24_probe_b_$N"
psql -q -c "create database $B" postgres || exit 2
# B holds a grant to the old shared name: exactly what a second clone mid-run looks like.
psql -q -d "$B" -c "do \$\$ begin if not exists (select 1 from pg_roles where rolname = 's011_probe') then create role s011_probe nologin; end if; end \$\$; grant usage on schema public to s011_probe;" || exit 2
OUT="$(sh artifacts/w2/w2.4/scripts/sqlsuite.sh "$A" "$MIGRATION" "$SUITE")"
STATUS=$?
echo "$OUT"
# Clean up: release B's grant, drop the role, drop both databases.
psql -q -d "$B" -c "drop owned by s011_probe" 2>/dev/null
psql -q -c "drop role if exists s011_probe" postgres 2>/dev/null
psql -q -c "drop database $A" postgres 2>/dev/null
psql -q -c "drop database $B" postgres 2>/dev/null
passes="$(echo "$OUT" | sed -n 's/^passes: //p')"
if [ "$STATUS" -ne 0 ]; then       # sqlsuite.sh itself failed (usage, create database, a migration that does not apply): the suite never ran, which is not a red suite
  echo "RIG FAILURE: sqlsuite.sh exited $STATUS before the suite could run"
  exit 2
fi
if echo "$OUT" | grep -qE "ERROR|FAIL" || [ -z "$passes" ] || [ "$passes" -eq 0 ]; then
  echo "RED: the suite failed on the probe role clash"
  exit 1
fi
echo "GREEN: the suite passed ($passes passes) beside a database holding a grant to the old shared probe role"
exit 0
