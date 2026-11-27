-- A deliberately broken stand-in for db/migrations/011_submit_v2.sql: it does not apply, so sqlsuite.sh cannot run the suite at all. Used only by
-- probe-role-clash.sh's own check that a suite that CANNOT RUN is reported as a rig failure (exit 2), not as a red suite (exit 1).
this is not sql;
