#!/usr/bin/env bash
# Red proof for the survivor ledger (ledger mode: --require-full --survivor-ledger). Full gate runs against the real ledger and doctored inputs;
# each case states the exit code and the message it must produce, and the script says PASS or FAIL for each. The real ledger must pass (exit 0).
#   (a) a survivor missing from the ledger      -> 1  NEW SURVIVOR
#   (b) the ledger lists a mutant that is killed -> 1  LISTED BUT NOT A SURVIVOR
#   (c) a ledger entry without an owner          -> 3  unusable ledger
#   (d) the real ledger                           -> 0  equals the ledger exactly
#   (e) the ledger is not valid JSON              -> 3  not valid JSON
#   (f) the ledger has no survivors array         -> 3  no survivors array
#   (g) an INERT mutant in the tree, and a ledger that lists the one survivor it adds (rls-table proof_inert)
#                                                 -> 1  INERT, and NO "NEW SURVIVOR" / "LISTED BUT NOT A SURVIVOR": the exit is the inert mutant ALONE
#   (i) the same tree with the real ledger        -> 1  INERT and NEW SURVIVOR (rls-table proof_inert): one run reports both problems
#   (h) an INFRA mutant (a suite that raises a plain exception) -> 3  INFRA (never counted as killed, never ledgered)
# Needs PG* (a superuser). Takes about 9 x the gate.
#   usage: db/tests/mutation-ledger-red.sh <out-dir>   output: <out-dir>/ledger-red.txt (first line: git rev-parse HEAD) and the gate run directories
# Exit: 0 every case behaved as stated; 1 at least one did not.
set -u
# The argument is checked HERE, not inside a command substitution: `${1:?}` in $(...) only kills the subshell, the script carried on and wrote
# /ledger-red.txt having measured nothing (followup-1 round 1, blocker 3). No argument is a usage error (64), never a pass.
[[ $# -eq 1 && -n "$1" ]] || { echo "usage: db/tests/mutation-ledger-red.sh <out-dir>   (needs PG*; runs the gate once per case)" >&2; exit 64; }
mkdir -p "$1" || exit 99
OUT="$(cd "$1" && pwd)" || exit 99
[[ -n "$OUT" && "$OUT" != / ]] || { echo "refusing to write into '$OUT'" >&2; exit 99; }
cd "$(dirname "$0")/../.." || exit 99
EXPECTED_CASES=9
ran=0
# LEDGER_RED_GATE points the proof at another gate (a stub, in tests/harness/ledger-red-usage.spec.ts: a gate that swallows stdin must make the run SHORT, which is a FAIL).
GATE="${LEDGER_RED_GATE:-db/tests/mutation_gate.sh}"
T="$(mktemp -d "${TMPDIR:-/tmp}/mledger.XXXXXX")" || exit 99
REAL=db/tests/mutation-survivors.json
node -e "
const fs = require('fs'); const l = JSON.parse(fs.readFileSync('$REAL', 'utf8')); const T = process.argv[1];
fs.writeFileSync(T + '/missing.json', JSON.stringify({ ...l, survivors: l.survivors.filter((s) => s.id !== 'policy outreach_message.staff_only ALL') }));
fs.writeFileSync(T + '/killed.json', JSON.stringify({ ...l, survivors: [...l.survivors, { id: 'policy business.business_access ALL', reason: 'doctored', owner: 'nobody', date: '2026-11-27' }] }));
fs.writeFileSync(T + '/noowner.json', JSON.stringify({ ...l, survivors: l.survivors.map((s, i) => (i === 0 ? { id: s.id, reason: s.reason, date: s.date } : s)) }));
fs.writeFileSync(T + '/badjson.json', '{ \"survivors\": [ { \"id\": ');
fs.writeFileSync(T + '/noarray.json', JSON.stringify({ about: l.about }));
// the real ledger plus the one survivor the inert-policy fixture adds (its RLS table), so the survivor set equals the ledger and only the INERT mutant is wrong
fs.writeFileSync(T + '/ginert.json', JSON.stringify({ ...l, survivors: [...l.survivors, { id: 'rls-table proof_inert', reason: 'proof fixture: the table added by 090_proof_inert_policy.sql', owner: 'proof', date: '2026-11-27' }] }));
" "$T" || exit 99
mkdir -p "$T/mig-inert" && cp db/migrations/*.sql artifacts/w6/followup-1/fixtures/090_proof_inert_policy.sql "$T/mig-inert/"
FIX=artifacts/mutation/proofs/g-boom-not-killed/fixture/setup-g.sh   # its boom suite raises a plain exception when contact_segment.staff_only is neutered
fails=0
{
  git rev-parse HEAD
  echo "gate $GATE sha256 $(shasum -a 256 "$GATE" | cut -d' ' -f1); ledger sha256 $(shasum -a 256 $REAL | cut -d' ' -f1)"
  echo
  # fields: title | name | ledger file | extra gate args | wanted exit | message that must appear | messages that must NOT appear, separated by ; (may be empty)
  while IFS='|' read -r title name ledger extra want msg absent; do
    f="$T/$ledger.json"; [[ "$ledger" == REAL ]] && f="$REAL"
    echo "### $title"
    # shellcheck disable=SC2086
    "$GATE" --require-full --survivor-ledger "$f" --out-root "$OUT/runs-$name" ${extra//@T/$T} > "$OUT/$name.out" 2>&1; rc=$?
    grep -E "^==> [0-9]+ mutants|::error|NEW SURVIVOR|LISTED BUT|GATE ERROR|INERT|INFRA|not valid JSON|no survivors array|without a|equals the ledger" "$OUT/$name.out" | cut -c1-230
    st=PASS; [[ $rc -eq $want ]] || st=FAIL; grep -q -- "$msg" "$OUT/$name.out" || st=FAIL
    IFS=';' read -ra nots <<< "${absent:-}"
    for n in ${nots[@]+"${nots[@]}"}; do
      if grep -q -- "$n" "$OUT/$name.out"; then st=FAIL; echo "'$n' appears and must not"; fi
    done
    echo "exit=$rc (wanted $want), message '$msg'${absent:+, absent '$absent'}: $st"; echo
    [[ $st == FAIL ]] && echo "$name" >> "$T/failed"
    ran=$((ran + 1))
  done <<CASES
(a) a survivor missing from the ledger|a|missing||1|NEW SURVIVOR
(b) the ledger lists a mutant that is killed|b|killed||1|LISTED BUT NOT A SURVIVOR
(c) a ledger entry without an owner|c|noowner||3|unusable
(d) the real ledger|d|REAL||0|equals the ledger exactly
(e) the ledger is not valid JSON|e|badjson||3|not valid JSON
(f) the ledger has no survivors array|f|noarray||3|no survivors array
(g) an INERT mutant in the tree, the ledger lists its table: the inert mutant ALONE|g|ginert|--migrations-dir @T/mig-inert|1|INERT|NEW SURVIVOR;LISTED BUT NOT A SURVIVOR;does not equal the ledger
(h) an INFRA mutant (a suite raises a plain exception)|h|REAL|--setup-file $FIX|3|INFRA|
(i) the same inert tree with the real ledger: inert AND the survivor the ledger lacks, in one run|i|REAL|--migrations-dir @T/mig-inert|1|NEW SURVIVOR (not in the ledger): rls-table proof_inert|
CASES
  if [[ $ran -ne $EXPECTED_CASES ]]; then echo "LEDGER RED PROOF: FAIL (ran $ran of $EXPECTED_CASES cases: nothing measured is not a pass)"; echo "short-run" >> "$T/failed"
  elif [[ -s "$T/failed" ]]; then echo "LEDGER RED PROOF: FAIL ($(tr '\n' ' ' < "$T/failed"))"
  else echo "LEDGER RED PROOF: PASS ($ran of $EXPECTED_CASES cases)"; fi
} > "$OUT/ledger-red.txt" 2>&1
cat "$OUT/ledger-red.txt"
[[ -s "$T/failed" ]] && exit 1
exit 0
