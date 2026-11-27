#!/usr/bin/env bash
# Re-measures the coin-flip statistics on the CURRENT gate (including norm_line).
# Mode A: unconditional flake, 20 runs, expect exit 2 (control fails).
# Mode B: flake only on the mutant, 40 runs each at --confirm-runs 1 and 3 (exit 0 = false kill, 1 = survived, 3 = INFRA).
# Needs the standard PG* env vars (superuser, throwaway Postgres 16). Writes modeA/ modeB-N1/ modeB-N3/ next to this
# script (per-run output and exit-codes.txt) and summary.txt with the distributions and the gate sha256.
set -u
cd "$(dirname "$0")/../../../.." || exit 99
G=db/tests/mutation_gate.sh
J=artifacts/mutation/proofs/j-coin-flip
OUT="$(mktemp -d "${TMPDIR:-/tmp}/mg-j.XXXXXX")" || exit 99
STAMP="$OUT/stamp"; : > "$STAMP"; sleep 1
measure() {  # measure <dir> <runs> <setup> <extra-gate-args...>
  local d=$1 n=$2 s=$3; shift 3
  mkdir -p "$J/$d"; : > "$J/$d/exit-codes.txt"
  local i
  for i in $(seq -w 1 "$n"); do
    $G --setup-file "$J/fixture/$s" --only-policy contact_segment.staff_only --out-root "$OUT/runs" "$@" > "$J/$d/run-$i.out" 2>&1
    echo "run $i exit $?" >> "$J/$d/exit-codes.txt"
  done
}
measure modeA 20 setup-a.sh
measure modeB-N1 40 setup-b.sh --confirm-runs 1
measure modeB-N3 40 setup-b.sh --confirm-runs 3
{
  echo "gate sha256 $(shasum -a 256 $G | cut -d' ' -f1), repo $(git rev-parse --short HEAD), $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  for d in modeA modeB-N1 modeB-N3; do
    echo "$d: $(awk '{print "exit " $4}' "$J/$d/exit-codes.txt" | sort | uniq -c | awk '{printf "%s=%s  ", $3, $1}')"
  done
} > "$J/summary.txt"
export REPO="$(pwd)" T="$OUT" TMPD="${TMPDIR:-/tmp}"
find "$J" -type f -newer "$STAMP" -name '*.out' -print0 \
  | xargs -0 perl -pi -e 's/\Q$ENV{REPO}\E/<repo>/g; s/\Q$ENV{T}\E/<tmp>/g; s/\Q$ENV{TMPD}\E/<tmp>/g; s#/(?:private/)?tmp/claude-\d+#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g'
cat "$J/summary.txt"
