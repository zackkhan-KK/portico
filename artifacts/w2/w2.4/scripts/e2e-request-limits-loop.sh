#!/bin/bash
# W2.8.1: runs request-limits.spec.ts (or a subset) against the SERVED app many times in one go, optionally with the machine's CPUs busy, so a race in a raw-socket test shows up on
# demand instead of once a day.
#   artifacts/w2/w2.4/scripts/e2e-request-limits-loop.sh <repeats> <busy cpu burners> [playwright grep args, e.g. -g "5 MB urlencoded"]
# Pass the spec file name FIRST when you add Playwright arguments (request-limits.spec.ts --grep-invert "..."): any argument replaces the default spec list, so a bare --grep-invert runs
# the WHOLE suite. Two tests do not repeat on one served app, for reasons that are not races: "five files of exactly 10 MB" is 50 MB a go and meets the per-source upload quota
# (429) from the fifth repeat, and the two drip tests last a minute and more each; exclude them from a loop (--grep-invert "five files|dripped|a byte at a time") and run them once.
# It serves the app once (artifacts/w2/w2.2/round3/scripts/run.sh does that), then Playwright runs the selected tests <repeats> times (--repeat-each). The burners are `yes`
# processes THIS script starts; it stops exactly those pids when it ends. Exit status is Playwright's: 0 only when every repeat passed.
# env: PGHOST PGPORT PGUSER PGPASSWORD (a superuser on a throwaway server), as run.sh needs.
REPEATS="${1:?repeats}"; BURNERS="${2:?busy burners (0 for none)}"; shift 2
ROOT="$(cd "$(dirname "$0")/../../../.." && pwd)"
PIDS=()
cleanup() { for p in "${PIDS[@]}"; do kill "$p" 2>/dev/null; done; }
trap cleanup EXIT
for _ in $(seq 1 "$BURNERS"); do yes > /dev/null & PIDS+=($!); done
echo "burners: ${#PIDS[@]} (pids ${PIDS[*]:-none}); repeats: $REPEATS"
cd "$ROOT" || exit 2
unset SERVE_APP COUNT_PROBE
SPEC_ARGS=("$@")
[ "${#SPEC_ARGS[@]}" -eq 0 ] && SPEC_ARGS=(request-limits.spec.ts)
# TEST_TIMEOUT_MS: the per-test timeout (Playwright's default is 30 s). With CPU burners running, the SHARED `surfaces` fixture (it launches and closes a Chromium for every test) is what
# takes 10 to 30 s, not the post: measured, the server's 413 arrives in about 30 ms in those same runs. A loaded loop gives the harness room (TEST_TIMEOUT_MS=120000) so that what fails is the product.
artifacts/w2/w2.2/round3/scripts/run.sh "${SPEC_ARGS[@]}" --repeat-each="$REPEATS" --workers="${WORKERS:-1}" --timeout="${TEST_TIMEOUT_MS:-30000}"
