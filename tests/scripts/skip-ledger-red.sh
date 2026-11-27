#!/usr/bin/env bash
# Red proof for the expected-skip ledger: runs the check against a real Playwright results.json and three DOCTORED copies of the
# ledger. Each must fail (exit 1) with the named message; the real ledger must pass (exit 0).
#   usage: tests/scripts/skip-ledger-red.sh <results.json>      (output: stdout; commit it as evidence)
set -u
RES=$(cd "$(dirname "${1:?results.json from a CI-conditions run}")" && pwd)/$(basename "$1")
cd "$(dirname "$0")/.."
T="$(mktemp -d "${TMPDIR:-/tmp}/ledger-red.XXXXXX")" || exit 99
node -e "
const fs = require('fs'); const l = JSON.parse(fs.readFileSync('expected-skips.json', 'utf8')); const T = process.argv[1];
fs.writeFileSync(T + '/missing.json', JSON.stringify({ ...l, entries: l.entries.filter((e, i) => i !== 5) }));
fs.writeFileSync(T + '/extra.json', JSON.stringify({ ...l, entries: [...l.entries,
  { id: 'authz › authz/matrix.spec.ts › POST /api/auth/staff/login › anonymous -> 400', waitsOn: ['API: POST /api/auth/staff/login'] },
  { id: 'e2e › e2e/flows/f9-gone.spec.ts › F9 › vanished', waitsOn: ['Web: ui:x'] }] }));
fs.writeFileSync(T + '/reason.json', JSON.stringify({ ...l, entries: l.entries.map((e, i) => (i === 7 ? { ...e, waitsOn: ['Web: ui:somewhere-else'] } : e)) }));
" "$T"
run() { echo "### $1"; node scripts/skip-ledger.ts --check "$RES" "$2" 2>&1 | cut -c1-240; echo "exit=${PIPESTATUS[0]}"; echo; }
run "(a) the ledger is missing one entry: a test skips that is not listed" "$T/missing.json"
run "(b) the ledger lists a test that passes and one that no longer exists" "$T/extra.json"
run "(c) a listed test still skips, for a different reason than the ledger says" "$T/reason.json"
run "(d) the real ledger" "$PWD/expected-skips.json"
