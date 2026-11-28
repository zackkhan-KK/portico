#!/usr/bin/env bash
# Proof runner for the axe gate's animation wait (W9, 28 Nov). Every log starts with `git rev-parse HEAD`.
#   tests/scripts/axe-settle-proof.sh spec    <out-dir>   the settle spec and the existing gate spec, harness project, no retries
#   tests/scripts/axe-settle-proof.sh mutants <out-dir>   the clean spec, then each mutant of fixtures/a11y.ts: every one must be KILLED
# <out-dir> is relative to the repository root. The harness project needs no app and no database; it does need Chromium.
# Refuses a dirty tests/ tree, so a log can only describe the commit it names. A mutant is applied by exact-string replacement
# (a source that drifted fails loudly as NOT APPLIED, never as a silent survivor) and always restored.
set -uo pipefail
ROOT=$(git -C "$(dirname "$0")" rev-parse --show-toplevel); cd "$ROOT"
HEAD_SHA=$(git rev-parse HEAD)
MODE="${1:?mode: spec | mutants}"; OUT="$ROOT/${2:?out-dir}"; mkdir -p "$OUT"
git diff --quiet HEAD -- tests || { echo "tests/ differs from HEAD $HEAD_SHA: commit first, so the log names the code it ran" >&2; exit 2; }
stamp() { local f="$1"; shift; { echo "$HEAD_SHA"; echo "\$ $*"; "$@"; echo "exit=$?"; } > "$f" 2>&1; tail -1 "$f"; }
SPEC=(npx playwright test --project=harness harness/a11y-settle.spec.ts --reporter=list --retries=0)
unset CI
case "$MODE" in
  spec)
    cd tests
    stamp "$OUT/spec.log" npx playwright test --project=harness harness/a11y-settle.spec.ts harness/a11y-gate.spec.ts --reporter=list --retries=0
    ;;
  mutants)
    F=tests/fixtures/a11y.ts; ORIG=$(mktemp "${TMPDIR:-/tmp}/a11y.orig.XXXXXX"); cp "$F" "$ORIG"
    trap 'cp "$ORIG" "$ROOT/$F"; rm -f "$ORIG"' EXIT
    mkdir -p "$OUT/mutants"; SUMMARY="$OUT/mutants.log"; { echo "$HEAD_SHA"; echo "mutants of $F"; } > "$SUMMARY"
    (cd tests && stamp "$OUT/mutants/clean.log" "${SPEC[@]}") | sed 's/^/clean: /' | tee -a "$SUMMARY"
    # name | exact text in the source | its replacement | what it models
    MUTANTS=(
      "M1-wait-removed|  await settleAnimations(page);|  // MUTANT: the wait is gone|the gate samples axe at once, as it did before this change"
      "M2-timeout-swallowed|  if (stuck.length) {|  if (false) {|something still running at the timeout is ignored instead of failing"
      "M3-waits-for-infinite|const finite = (a: Animation) => Number.isFinite(Number(a.effect?.getComputedTiming().endTime));|const finite = (_a: Animation) => true;|an animation that never ends is waited for"
      "M4-no-recheck|        if (running().length === 0) return [] as string[];|        return [] as string[];|the gate stops after the first quiet frames, so a transition started by a finished one is missed"
    )
    kills=0
    for m in "${MUTANTS[@]}"; do
      IFS='|' read -r name from to why <<< "$m"
      cp "$ORIG" "$F"
      if ! FROM="$from" TO="$to" python3 - "$F" <<'PY'
import os, sys
p = sys.argv[1]; s = open(p).read(); f = os.environ["FROM"]
if s.count(f) != 1: sys.exit(3)
open(p, "w").write(s.replace(f, os.environ["TO"]))
PY
      then echo "$name: NOT APPLIED (the source no longer contains the text)" | tee -a "$SUMMARY"; exit 3; fi
      (cd tests && stamp "$OUT/mutants/$name.log" "${SPEC[@]}") > /dev/null
      code=$(tail -1 "$OUT/mutants/$name.log" | sed 's/exit=//')
      failed=$(grep -E '^\s+✘' "$OUT/mutants/$name.log" | sed -E 's/.*› //; s/ \([0-9.]+m?s\)$//' | paste -sd ';' -)
      if [ "$code" != 0 ]; then kills=$((kills+1)); echo "$name: KILLED ($why) by: $failed" | tee -a "$SUMMARY"
      else echo "$name: SURVIVED ($why)" | tee -a "$SUMMARY"; fi
    done
    cp "$ORIG" "$F"; git diff --quiet HEAD -- tests && echo "restored: tests/ equals HEAD" | tee -a "$SUMMARY"
    echo "mutants: $kills of ${#MUTANTS[@]} killed" | tee -a "$SUMMARY"
    [ "$kills" = "${#MUTANTS[@]}" ]
    ;;
  *) echo "unknown mode $MODE" >&2; exit 2 ;;
esac
