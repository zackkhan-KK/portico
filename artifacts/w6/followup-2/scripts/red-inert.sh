#!/usr/bin/env bash
# b4-inert-red.txt: the gate as it was BEFORE round 1 item 4 (it exited for an inert mutant before printing the ledger comparison) on the inert tree with the real ledger.
# Generated in its final form. Needs PG* (a superuser, a throwaway Postgres 16).
#   usage: red-inert.sh <log> [commit whose db/tests/mutation_gate.sh is the "old" gate; default c9e4b23~1]
set -u
cd "$(dirname "$0")/../../../.." || exit 1
log=$1; old=${2:-c9e4b23~1}
T=$(mktemp -d "${TMPDIR:-/tmp}/inert.XXXXXX")
gate=db/tests/mutation_gate_old.sh
git show "$old:db/tests/mutation_gate.sh" > "$gate"; chmod +x "$gate"
mkdir -p "$T/mig" && cp db/migrations/*.sql artifacts/w6/followup-1/fixtures/090_proof_inert_policy.sql "$T/mig/"
{
  git rev-parse HEAD
  echo "gate: db/tests/mutation_gate.sh as of $old, sha256 $(shasum -a 256 "$gate" | cut -d' ' -f1)"
  echo "tree: db/migrations + artifacts/w6/followup-1/fixtures/090_proof_inert_policy.sql; ledger: db/tests/mutation-survivors.json (sha256 $(shasum -a 256 db/tests/mutation-survivors.json | cut -d' ' -f1))"
  echo
  "$gate" --require-full --survivor-ledger db/tests/mutation-survivors.json --migrations-dir "$T/mig" --out-root "$T/out" 2>&1 | grep -E "^==> [0-9]+ mutants|::error|NEW SURVIVOR|LISTED BUT|INERT" | cut -c1-200
  echo "exit=${PIPESTATUS[0]}"
} 2>&1 | sed -E "s#$PWD#<repo>#g; s#$T#<tmp>#g" > "$log"
rm "$gate"
cat "$log"
