#!/usr/bin/env bash
# Red proof for the survivor ledger: full gate runs against the real ledger and three DOCTORED copies. Each doctored copy must fail
# the run (exit 1) with the named message; the real ledger must pass (exit 0). Needs PG* (a superuser). Takes about 4 x the gate.
#   usage: db/tests/mutation-ledger-red.sh <out-dir>          output: <out-dir>/ledger-red.txt (and the gate run directories)
set -u
cd "$(dirname "$0")/../.."
OUT=$(mkdir -p "${1:?out dir}" && cd "$1" && pwd)
T="$(mktemp -d "${TMPDIR:-/tmp}/mledger.XXXXXX")" || exit 99
node -e "
const fs = require('fs'); const l = JSON.parse(fs.readFileSync('db/tests/mutation-survivors.json', 'utf8')); const T = process.argv[1];
// (a) a survivor that is not listed: drop one entry
fs.writeFileSync(T + '/missing.json', JSON.stringify({ ...l, survivors: l.survivors.filter((s) => s.id !== 'policy outreach_message.staff_only ALL') }));
// (b) a listed survivor that is in fact killed: list a policy a suite does notice
fs.writeFileSync(T + '/killed.json', JSON.stringify({ ...l, survivors: [...l.survivors, { id: 'policy business.business_access ALL', reason: 'doctored', owner: 'nobody', date: '2026-11-27' }] }));
// (c) an entry with no owner: the ledger is unusable (exit 3)
fs.writeFileSync(T + '/noowner.json', JSON.stringify({ ...l, survivors: l.survivors.map((s, i) => (i === 0 ? { id: s.id, reason: s.reason, date: s.date } : s)) }));
" "$T"
{
  for c in "(a) a survivor missing from the ledger|missing" "(b) the ledger lists a mutant that is killed|killed" "(c) a ledger entry without an owner|noowner" "(d) the real ledger|REAL"; do
    title="${c%%|*}"; k="${c##*|}"; f="$T/$k.json"; [[ "$k" == REAL ]] && f="db/tests/mutation-survivors.json"
    echo "### $title"
    db/tests/mutation_gate.sh --require-full --survivor-ledger "$f" --out-root "$OUT/runs" 2>&1 | grep -E "^==>.*mutants|survivor set|::error|NEW SURVIVOR|LISTED BUT|GATE ERROR|ledger" | cut -c1-230
    echo "exit=${PIPESTATUS[0]}"; echo
  done
} > "$OUT/ledger-red.txt" 2>&1
cat "$OUT/ledger-red.txt"
