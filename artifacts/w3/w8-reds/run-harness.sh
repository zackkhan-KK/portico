#!/usr/bin/env bash
# The Playwright harness project (tests/: npm run test:harness) as one HEAD-stamped log: artifacts/w3/w8-reds/<log name>.log.
#   artifacts/w3/w8-reds/run-harness.sh <log name>
# REFUSES when src/, tests/ or db/ differ from HEAD. Exit: Playwright's.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
name="${1:?usage: run-harness.sh <log name>}"
if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first)." >&2; exit 3
fi
out="artifacts/w3/w8-reds/${name}.log"
{
  git rev-parse HEAD
  echo "# command: (cd tests && npx playwright test --project=harness --reporter=list)"
  ( cd tests && npx playwright test --project=harness --reporter=list 2>&1 ) | sed -E "s#$PWD#<repo>#g; s/ \([0-9.]+m?s\)//"
  echo "exit=${PIPESTATUS[0]}"
} > "$out"
tail -6 "$out"
grep -q '^exit=0$' "$out"
