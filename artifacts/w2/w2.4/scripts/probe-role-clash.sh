#!/bin/sh
# usage: probe-role-clash.sh
# Reproduces the W5.2 finding for db/tests/submit_v2_011_test.sql: the suite's probe role is CLUSTER-wide, so a second database that
# holds a grant to it (another clone mid-run) makes the first database's `drop role` fail. The script builds database A, leaves a grant
# to the OLD shared name in database B, then runs the suite on A. Red = the suite reports an ERROR on the probe role; green = it does not
# (the role's name now carries the database's name, so B's grant is a different role).
# The connection is the standard PG* environment (a superuser on a throwaway server). Run from anywhere.
cd "$(dirname "$0")/../../../.." || exit 1
: "${PGHOST:?set PGHOST, PGPORT, PGUSER and PGPASSWORD (a superuser on a throwaway server)}"
N="$$"
A="w24_probe_a_$N"; B="w24_probe_b_$N"
psql -q -c "create database $B" postgres || exit 1
# B holds a grant to the old shared name: exactly what a second clone mid-run looks like.
psql -q -d "$B" -c "do \$\$ begin if not exists (select 1 from pg_roles where rolname = 's011_probe') then create role s011_probe nologin; end if; end \$\$; grant usage on schema public to s011_probe;" || exit 1
sh artifacts/w2/w2.4/scripts/sqlsuite.sh "$A" db/migrations/011_submit_v2.sql
# Clean up: release B's grant, drop the role, drop both databases.
psql -q -d "$B" -c "drop owned by s011_probe" 2>/dev/null
psql -q -c "drop role if exists s011_probe" postgres 2>/dev/null
psql -q -c "drop database $A" postgres 2>/dev/null
psql -q -c "drop database $B" postgres 2>/dev/null
