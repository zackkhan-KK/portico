#!/usr/bin/env bash
# b2-f8-red.txt: the F8 test as it was committed in 5b8db6a (not gated by a surface probe) against an app on main (no migration 011). Generated in its final form.
#   usage: red-f8.sh <log> <base url> <database url>
set -u
cd "$(dirname "$0")/../../../.." || exit 1
log=$1; base=$2; db=$3
tmp=tests/e2e/flows/f1-old-tmp.spec.ts
git show 5b8db6a:tests/e2e/flows/f1-public-registration.spec.ts > "$tmp"
export PORTICO_BASE_URL=$base PORTICO_IGNORE_HTTPS_ERRORS=1 CI=1 DATABASE_URL=$db PORTICO_OUTBOX_PATH="$(mktemp -d "${TMPDIR:-/tmp}/served-outbox.XXXXXX")"
{
  git rev-parse HEAD
  echo "spec: tests/e2e/flows/f1-public-registration.spec.ts as committed in 5b8db6a (sha256 $(shasum -a 256 "$tmp" | cut -d' ' -f1))"
  echo "app: $base (main, no migration 011)"
  echo
  (cd tests && npx playwright test e2e/flows/f1-old-tmp.spec.ts --project=e2e -g "DIFFERENT body" --retries=0 2>&1 | grep -E "Expected|Received|passed|failed|skipped|the second body" | sed -E 's/ \([0-9.]+m?s\)//' | head)
} 2>&1 | sed -E "s#$PWD#<repo>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#postgresql://[^@]*@#postgresql://<credentials>@#g" > "$log"
rm "$tmp"
cat "$log" | cut -c1-200
