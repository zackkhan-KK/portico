#!/usr/bin/env bash
# The /etc/hosts finding, red and green, from committed scripts, at the sha under test. Each case runs the app job of bin/ci-rehearsal.mjs up to and including the "Tenant hosts" step on a container whose
# /etc/hosts has NO final newline (--mangle-hosts), and records the step's own exit code and what the tenant hosts resolve to afterwards (the runner prints getent ahostsv4, the same lookup the step uses).
#   artifacts/w6/ci-rehearsal/scripts/hosts-proof.sh <out dir> [docker image]
#   R1  the ORIGINAL step (the commit before any hosts fix: a bare `echo >> /etc/hosts`, no check)   step exit 0, and the names resolve to the machine's address: nothing notices
#   R2  the FINAL check with the ORIGINAL write (doctored workflow: the check, but `echo` instead of the printf with a leading newline)   the step exits 1 with the ::error
#   G   the FINAL step, as committed at HEAD                                                           step exit 0, both names resolve to 127.0.0.1
# --until makes each run PARTIAL (exit 1 by design); the verdict here reads the step's own exit code and the resolved address from the log. Exit 0 only when all three cases are as described.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
OUT="${1:?out dir}"; IMAGE="${2:-portico-ci-base:w6-sdk300}"
[[ -z "$(git status --porcelain -- bin .github)" ]] || { echo "commit first: the tree under test is HEAD" >&2; exit 2; }
mkdir -p "$OUT"; T="$(mktemp -d "${TMPDIR:-/tmp}/hostsproof.XXXXXX")"
ORIGINAL="$(git log --format=%H -S'sudo tee -a /etc/hosts' -- .github/workflows/portico-tests.yml | tail -1)"
# the first commit that had the line is the original step; its tree is the one before any fix
git show "$ORIGINAL:.github/workflows/portico-tests.yml" | grep -q 'echo "127.0.0.1 lakeforest.localhost othercity.localhost" | sudo tee -a /etc/hosts' || { echo "could not find the original step at $ORIGINAL" >&2; exit 3; }
git show HEAD:.github/workflows/portico-tests.yml > "$T/wf-final-check-old-write.yml"
node -e '
const fs = require("fs"); const f = process.argv[1]; let t = fs.readFileSync(f, "utf8");
const was = "printf \x27\\n127.0.0.1 lakeforest.localhost othercity.localhost\\n\x27 | sudo tee -a /etc/hosts";
if (!t.includes(was)) { console.error("the final write line was not found"); process.exit(3); }
t = t.replace(was, "echo \"127.0.0.1 lakeforest.localhost othercity.localhost\" | sudo tee -a /etc/hosts"); fs.writeFileSync(f, t);' "$T/wf-final-check-old-write.yml" || exit 3
bad=0
one() {  # name, runner args, expected step exit, expected address pattern in the resolved section ("" = none required), label
  local name="$1" want_step="$2" want_addr="$3" label="$4"; shift 4
  local raw="$T/$name.raw" rc; mkdir -p "$T/logs-$name"
  node bin/ci-rehearsal.mjs --image "$IMAGE" --jobs app --mangle-hosts --until "Tenant hosts" --logs "$T/logs-$name" "$@" > "$raw" 2>&1; rc=$?
  local log="$T/logs-$name/app.txt" step_exit addr verdict=PASS
  step_exit="$(awk '/^### \[[0-9]+\] Tenant hosts/{f=1} f&&/^-> exit/{print $3; exit}' "$log" | tr -d ',')"
  addr="$(awk '/what the tenant hosts resolve to/{f=1;next} f' "$log" | head -2 | awk '{print $1}' | tr '\n' ' ')"
  [[ "$step_exit" == "$want_step" ]] || verdict="FAIL (step exit $step_exit, wanted $want_step)"
  if [[ -n "$want_addr" ]] && ! grep -Eq "$want_addr" <<< "$addr"; then verdict="FAIL (resolved '$addr', wanted /$want_addr/)"; fi
  { git rev-parse HEAD; echo "case $name: $label"; echo "runner: node bin/ci-rehearsal.mjs --jobs app --mangle-hosts --until \"Tenant hosts\" $*   (runner exit $rc: PARTIAL by design)"
    echo "the Tenant hosts step's own exit code: $step_exit (wanted $want_step); the tenant hosts resolve (IPv4) to: $addr"; echo "VERDICT: $verdict"; echo; echo "--- the runner's log of the app job"; cat "$log"; } > "$OUT/$name.txt"
  echo "$name: $verdict"; [[ "$verdict" == PASS ]] || bad=1
}
one R1-original-step        0 '^172\.|^10\.|^192\.168\.' "the original step (commit ${ORIGINAL:0:7}) on a file without a final newline: it exits 0, and the names resolve to the machine, not to loopback" --ref "$ORIGINAL"
one R2-final-check-old-write 1 '' "the final check with the original write (doctored workflow, sha256 $(shasum -a 256 "$T/wf-final-check-old-write.yml" | cut -c1-16)): the step must fail" --workflow "$T/wf-final-check-old-write.yml"
one G-final-step             0 '^127\.0\.0\.1 127\.0\.0\.1' "the final step at HEAD: both names resolve to 127.0.0.1"
exit $bad
