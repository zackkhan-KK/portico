#!/usr/bin/env bash
# Red proof for the survivor ledger (ledger mode: --require-full --survivor-ledger). Full gate runs against the real ledger and doctored inputs;
# each case states the exit code and the message it must produce, and the script says PASS or FAIL for each. The real ledger must pass (exit 0).
#   (a) a survivor missing from the ledger      -> 1  NEW SURVIVOR
#   (b) the ledger lists a mutant that is killed -> 1  LISTED BUT NOT A SURVIVOR
#   (c) a ledger entry without an owner          -> 3  unusable ledger
#   (d) the real ledger                           -> 0  equals the ledger exactly
#   (e) the ledger is not valid JSON              -> 3  not valid JSON
#   (f) the ledger has no survivors array         -> 3  no survivors array
#   (g) an INERT mutant in the tree               -> 1  INERT (the real ledger would otherwise pass: inert is never ledgered)
#   (h) an INFRA mutant (a suite that raises a plain exception) -> 3  INFRA (never counted as killed, never ledgered)
# Needs PG* (a superuser). Takes about 8 x the gate.
#   usage: db/tests/mutation-ledger-red.sh <out-dir>   output: <out-dir>/ledger-red.txt (first line: git rev-parse HEAD) and the gate run directories
# Exit: 0 every case behaved as stated; 1 at least one did not.
set -u
cd "$(dirname "$0")/../.."
OUT=$(mkdir -p "${1:?out dir}" && cd "$1" && pwd)
T="$(mktemp -d "${TMPDIR:-/tmp}/mledger.XXXXXX")" || exit 99
REAL=db/tests/mutation-survivors.json
node -e "
const fs = require('fs'); const l = JSON.parse(fs.readFileSync('$REAL', 'utf8')); const T = process.argv[1];
fs.writeFileSync(T + '/missing.json', JSON.stringify({ ...l, survivors: l.survivors.filter((s) => s.id !== 'policy outreach_message.staff_only ALL') }));
fs.writeFileSync(T + '/killed.json', JSON.stringify({ ...l, survivors: [...l.survivors, { id: 'policy business.business_access ALL', reason: 'doctored', owner: 'nobody', date: '2026-11-27' }] }));
fs.writeFileSync(T + '/noowner.json', JSON.stringify({ ...l, survivors: l.survivors.map((s, i) => (i === 0 ? { id: s.id, reason: s.reason, date: s.date } : s)) }));
fs.writeFileSync(T + '/badjson.json', '{ \"survivors\": [ { \"id\": ');
fs.writeFileSync(T + '/noarray.json', JSON.stringify({ about: l.about }));
" "$T" || exit 99
mkdir -p "$T/mig-inert" && cp db/migrations/*.sql artifacts/w6/followup-1/fixtures/090_proof_inert_policy.sql "$T/mig-inert/"
FIX=artifacts/mutation/proofs/g-boom-not-killed/fixture/setup-g.sh   # its boom suite raises a plain exception when contact_segment.staff_only is neutered
fails=0
{
  git rev-parse HEAD
  echo "gate sha256 $(shasum -a 256 db/tests/mutation_gate.sh | cut -d' ' -f1); ledger sha256 $(shasum -a 256 $REAL | cut -d' ' -f1)"
  echo
  # title | name | ledger file | extra gate args | wanted exit | message that must appear
  while IFS='|' read -r title name ledger extra want msg; do
    f="$T/$ledger.json"; [[ "$ledger" == REAL ]] && f="$REAL"
    echo "### $title"
    # shellcheck disable=SC2086
    db/tests/mutation_gate.sh --require-full --survivor-ledger "$f" --out-root "$OUT/runs-$name" ${extra//@T/$T} > "$OUT/$name.out" 2>&1; rc=$?
    grep -E "^==> [0-9]+ mutants|::error|NEW SURVIVOR|LISTED BUT|GATE ERROR|INERT|INFRA|not valid JSON|no survivors array|without a|equals the ledger" "$OUT/$name.out" | cut -c1-230
    st=PASS; [[ $rc -eq $want ]] || st=FAIL; grep -q -- "$msg" "$OUT/$name.out" || st=FAIL
    echo "exit=$rc (wanted $want), message '$msg': $st"; echo
    [[ $st == FAIL ]] && echo "$name" >> "$T/failed"
  done <<CASES
(a) a survivor missing from the ledger|a|missing||1|NEW SURVIVOR
(b) the ledger lists a mutant that is killed|b|killed||1|LISTED BUT NOT A SURVIVOR
(c) a ledger entry without an owner|c|noowner||3|unusable
(d) the real ledger|d|REAL||0|equals the ledger exactly
(e) the ledger is not valid JSON|e|badjson||3|not valid JSON
(f) the ledger has no survivors array|f|noarray||3|no survivors array
(g) an INERT mutant in the tree (the real ledger would otherwise pass)|g|REAL|--migrations-dir @T/mig-inert|1|INERT
(h) an INFRA mutant (a suite raises a plain exception)|h|REAL|--setup-file $FIX|3|INFRA
CASES
  if [[ -s "$T/failed" ]]; then echo "LEDGER RED PROOF: FAIL ($(tr '\n' ' ' < "$T/failed"))"; else echo "LEDGER RED PROOF: PASS (8 of 8 cases)"; fi
} > "$OUT/ledger-red.txt" 2>&1
cat "$OUT/ledger-red.txt"
[[ -s "$T/failed" ]] && exit 1
exit 0
