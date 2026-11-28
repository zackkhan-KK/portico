#!/usr/bin/env bash
# Proof runner for the axe gate's animation wait (W9, 28 Nov). Every log starts with `git rev-parse HEAD`.
#   tests/scripts/axe-settle-proof.sh spec <out-dir>   the settle spec and the existing gate spec, harness project, no retries
# <out-dir> is relative to the repository root. The harness project needs no app and no database; it does need Chromium.
set -uo pipefail
ROOT=$(git -C "$(dirname "$0")" rev-parse --show-toplevel); cd "$ROOT"
HEAD_SHA=$(git rev-parse HEAD)
MODE="${1:?mode: spec}"; OUT="$ROOT/${2:?out-dir}"; mkdir -p "$OUT"
stamp() { local f="$1"; shift; { echo "$HEAD_SHA"; echo "\$ $*"; "$@"; echo "exit=$?"; } > "$f" 2>&1; tail -1 "$f"; }
case "$MODE" in
  spec)
    cd tests && unset CI
    stamp "$OUT/spec.log" npx playwright test --project=harness harness/a11y-settle.spec.ts harness/a11y-gate.spec.ts --reporter=list --retries=0
    ;;
  *) echo "unknown mode $MODE" >&2; exit 2 ;;
esac
