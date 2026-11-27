#!/bin/bash
# W2.8.1: runs request-limits.spec.ts (or a subset) against the SERVED app many times in one go, optionally with the machine's CPUs busy, so a race in a raw-socket test shows up on
# demand instead of once a day.
#   artifacts/w2/w2.4/scripts/e2e-request-limits-loop.sh <repeats> <busy cpu burners> [playwright grep args, e.g. -g "5 MB urlencoded"]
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
artifacts/w2/w2.2/round3/scripts/run.sh "${SPEC_ARGS[@]}" --repeat-each="$REPEATS" --workers="${WORKERS:-1}"
