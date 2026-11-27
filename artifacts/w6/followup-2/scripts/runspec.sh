#!/usr/bin/env bash
# Records one harness spec run (no server needed). The log is GENERATED in its final form: first line git rev-parse HEAD, then the sha256 of the spec and of every
# file named on the command line, then the Playwright list output; paths of throwaway files are written as <tmp> by this script while it writes the log. Nothing edits a log afterwards.
#   usage: runspec.sh <log> <spec path under tests/> [files whose sha256 is recorded...]
#   env:   any variable the spec reads (LEDGER_RED_SCRIPT, COUNT_PROBE_SCRIPT, PROBE_MODULE, FINDER_MODULE, REGISTRATION_GUARD)
set -u
cd "$(dirname "$0")/../../../.." || exit 1
log=$1; spec=$2; shift 2
{
  git rev-parse HEAD
  for f in "tests/$spec" "$@"; do echo "$f sha256 $(shasum -a 256 "$f" | cut -d' ' -f1)"; done
  echo
  (cd tests && npx playwright test "$spec" --project=harness --reporter=list 2>&1 | sed -E 's/ \([0-9.]+m?s\)//' | grep -v '^$')
} 2>&1 | sed -E "s#$PWD#<repo>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#/private/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g" > "$log"
grep -E "passed|failed" "$log" | tail -2
