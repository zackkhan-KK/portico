#!/usr/bin/env bash
# Records a served ledger run (authz + e2e, CI conditions) against an app already serving, then the skip-ledger check. Generated in its final form (see runspec.sh).
#   usage: served-ledger.sh <log> <base url> <database url> [playwright args...]
#   env:   PORTICO_OUTBOX_PATH (default: a fresh empty directory, as the CI app job gives the specs one)
set -u
cd "$(dirname "$0")/../../../.." || exit 1
log=$1; base=$2; db=$3; shift 3
export PORTICO_BASE_URL=$base PORTICO_IGNORE_HTTPS_ERRORS=1 CI=1 DATABASE_URL=$db
export PORTICO_OUTBOX_PATH="${PORTICO_OUTBOX_PATH:-$(mktemp -d "${TMPDIR:-/tmp}/served-outbox.XXXXXX")}"
unset PORTICO_STRICT_SURFACES PORTICO_TEST_ACCOUNTS
{
  git rev-parse HEAD
  for f in tests/e2e/flows/f1-public-registration.spec.ts tests/fixtures/surfaces.ts tests/expected-skips.json; do echo "$f sha256 $(shasum -a 256 "$f" | cut -d' ' -f1)"; done
  echo "app: $base, ledger mode"
  echo
  (cd tests && npx playwright test --project=authz --project=e2e "$@" 2>&1 | grep -E "passed|failed|skipped|✘" | sed -E 's/ \([0-9.]+m?s\)//' | tail -8
   echo "---- skips:check"; npm run -s skips:check -- test-results/results.json 2>&1 | tail -6)
} 2>&1 | sed -E "s#$PWD#<repo>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#/private/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#postgresql://[^@]*@#postgresql://<credentials>@#g" > "$log"
tail -4 "$log"
