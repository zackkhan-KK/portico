#!/usr/bin/env bash
# Red proof for the expected-skip ledger: runs the check against a real Playwright results.json, doctored copies of the ledger and of the report.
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

# (e) a PASSING test is deleted: the report loses one passed test, the skipped set is untouched. The pinned pass must be reported gone.
node -e "
const fs = require('fs'); const r = JSON.parse(fs.readFileSync(process.argv[1], 'utf8')); let removed = null;
const walk = (s) => { for (const sp of s.specs || []) { const i = sp.tests.findIndex((t) => t.status === 'expected'); if (i >= 0 && !removed) { removed = sp.title; sp.tests.splice(i, 1); } } (s.suites || []).forEach(walk); };
r.suites.forEach(walk); fs.writeFileSync(process.argv[2], JSON.stringify(r)); console.error('deleted passing test: ' + removed);
" "$RES" "$T/results-lost-pass.json"
echo "### (e) a passing test was deleted from the run (the number of passes drops by one)"
node scripts/skip-ledger.ts --check "$T/results-lost-pass.json" "$PWD/expected-skips.json" 2>&1 | cut -c1-240; echo "exit=${PIPESTATUS[0]}"; echo

# (g) a NEW passing test: the ledger pins one pass fewer than the run produces (a test that was added, or that stopped skipping)
node -e "
const fs = require('fs'); const l = JSON.parse(fs.readFileSync('expected-skips.json', 'utf8'));
fs.writeFileSync(process.argv[1], JSON.stringify({ ...l, passes: l.passes.slice(1) })); console.error('unpinned: ' + l.passes[0]);
" "$T/unpinned.json"
run "(g) a test passes that the ledger does not pin" "$T/unpinned.json"

# (f) the run produced no report at all
echo "### (f) results.json is missing"
node scripts/skip-ledger.ts --check "$T/does-not-exist.json" "$PWD/expected-skips.json" 2>&1 | cut -c1-240; echo "exit=${PIPESTATUS[0]}"
