#!/usr/bin/env bash
# One negative-control log per case: the rehearsal runner (bin/ci-rehearsal.mjs) must NEVER report green without running a job to its end. Each log starts with `git rev-parse HEAD`, then the
# command, the runner's output and its exit code, then the verdict of this script (PASS when the runner behaved as the case demands). Generated here, never by hand.
#   artifacts/w6/ci-rehearsal/scripts/negative-controls.sh <out dir> [docker image for the cases that run a container]
# Exit 0 only when every case behaved.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
OUT="${1:?out dir}"; IMAGE="${2:-portico-ci-base:w6-sdk300}"
[[ -z "$(git status --porcelain -- bin .github)" ]] || { echo "commit first: the tree under test is HEAD" >&2; exit 2; }
mkdir -p "$OUT"; T="$(mktemp -d "${TMPDIR:-/tmp}/negctl.XXXXXX")"
bad=0
# case <name> <wanted exit> <must appear in output, regex> <must NOT appear, regex or ""> -- <runner args>
case_() {
  local name="$1" want="$2" must="$3" mustnot="$4"; shift 5
  local log="$OUT/$name.txt" out rc verdict=PASS
  out="$(node bin/ci-rehearsal.mjs "$@" 2>&1)"; rc=$?
  # the job logs the run wrote (PARTIAL, ASSUMED, ... are written to the job's own log, not to stdout): checked and recorded with the output
  local ld=""; local prev=""; for a in "$@"; do [[ "$prev" == --logs ]] && ld="$a"; prev="$a"; done
  if [[ -n "$ld" ]]; then for lf in "$ld"/*.txt; do [[ -f "$lf" ]] && out+=$'\n'"--- job log $(basename "$lf")"$'\n'"$(cat "$lf")"; done; fi
  [[ $rc -eq $want ]] || verdict="FAIL (exit $rc, wanted $want)"
  grep -Eq -- "$must" <<< "$out" || verdict="FAIL (missing: $must)"
  if [[ -n "$mustnot" ]] && grep -Eq -- "$mustnot" <<< "$out"; then verdict="FAIL (must not appear: $mustnot)"; fi
  { git rev-parse HEAD; echo "case: $name"; echo "command: node bin/ci-rehearsal.mjs $*" | sed "s#$T#<tmp>#g"; echo "--- runner output"; echo "$out" | sed "s#$T#<tmp>#g"; echo "--- exit code $rc (wanted $want)"; echo "VERDICT: $verdict"; } > "$log"
  echo "$name: $verdict"; [[ "$verdict" == PASS ]] || bad=1
}
# a doctored workflow with one more job: the default job list must be DERIVED from the workflow, so the new job appears
git show HEAD:.github/workflows/portico-tests.yml > "$T/wf-plus-job.yml"
node -e '
const fs = require("fs"); const f = process.argv[1]; let t = fs.readFileSync(f, "utf8");
t = t.replace("\n  gate:\n", "\n  lint-job-added-by-the-negative-control:\n    runs-on: ubuntu-latest\n    steps:\n      - run: echo lint\n\n  gate:\n"); fs.writeFileSync(f, t);' "$T/wf-plus-job.yml"
grep -q "lint-job-added-by-the-negative-control" "$T/wf-plus-job.yml" || { echo "the doctored workflow was not made" >&2; exit 3; }

case_ 01-until-refused-in-default-logs   64 'must not land in the default logs directory' '' -- --jobs harness --until "npm ci"
case_ 02-until-is-partial                1  'PARTIAL \(stopped after step' '^harness: success' -- --image "$IMAGE" --jobs harness --until "npm ci" --logs "$T/partial-logs"
case_ 03-unknown-job-refused             64 'unknown job id "no-such-job"' '' -- --jobs harness,no-such-job
case_ 04-zero-jobs-ran                   1  'NOT GREEN: no job ran' '' -- --image "$IMAGE" --jobs ledger-red --logs "$T/zero-logs"
case_ 05-requested-job-skipped           1  'NOT GREEN: ledger-red=skipped' '' -- --image "$IMAGE" --jobs ledger-red,gate --logs "$T/skipped-logs"
case_ 06-assumed-needs-are-logged        0  'ASSUMED success \(not run\)' '' -- --image "$IMAGE" --jobs gate --logs "$T/assumed-logs"
case_ 07-default-list-is-derived         0  'would run: .*lint-job-added-by-the-negative-control' '' -- --list --workflow "$T/wf-plus-job.yml"
case_ 08-default-list-excludes-ledger-red 0 'excluded by default: ledger-red' 'would run: .*ledger-red' -- --list
case_ 09-nightly-includes-ledger-red     0  'would run: .*ledger-red' 'excluded by default: ledger-red' -- --list --event schedule
exit $bad
