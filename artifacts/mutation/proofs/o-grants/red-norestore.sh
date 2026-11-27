#!/usr/bin/env bash
# Red record for interrupt-r.sh: the same gate with the role restore removed from cleanup() must FAIL the proof (portico_app is left with
# BYPASSRLS on the cluster). This script then resets the role by hand so the cluster is clean again.
# Needs the standard PG* env vars (throwaway Postgres 16).
set -u
cd "$(dirname "$0")/../../../.." || exit 99
COPY=db/tests/mutation_gate_red_norestore.sh
grep -v '^  restore_roles   # after the workers are gone' db/tests/mutation_gate.sh > "$COPY"
chmod +x "$COPY"
if cmp -s "$COPY" db/tests/mutation_gate.sh; then echo "the mutated gate copy is identical to the real one; the filter matched nothing"; rm -f "$COPY"; exit 99; fi
MG_GATE="$COPY" artifacts/mutation/proofs/o-grants/interrupt-r.sh INT
rc=$?
rm -f "$COPY"
psql -X -q -d "${GATE_ADMIN_DB:-postgres}" -c "alter role portico_app nobypassrls"
echo "proof exit code: $rc (a red record wants non-zero)"
if [[ $rc -ne 0 ]]; then echo "RED RECORD: PASS (the proof fails without the restore)"; exit 0; fi
echo "RED RECORD: FAIL (the proof passed although the restore was removed)"; exit 1
