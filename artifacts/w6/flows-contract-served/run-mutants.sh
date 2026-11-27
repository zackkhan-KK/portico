#!/usr/bin/env bash
# Runs the F1, F4 (public half), F6 specs and the anonymous cells of the /register authz row, strict over HTTPS, against W2.2 with ONE
# defect applied at a time (mutants/*.patch), and records which tests go red and the FIRST error lines of each red test.
# A mutant is caught if at least one test fails (the standing F4 staff-accept failure, which waits on W4, does not count).
#   usage: run-mutants.sh <pristine W2.2 export> <work dir> [mutant names...]      (PG* = a superuser connection)
# Needs psql, dotnet, node. Each mutant: copy, patch, serve (serve-app.sh), run, stop. Output: results/<name>.txt
set -u
BASE=$(cd "${1:?pristine export}" && pwd); WORK=${2:?work dir}; shift 2
HERE="$(cd "$(dirname "$0")" && pwd)"; REPO="$(cd "$HERE/../../.." && pwd)"
mkdir -p "$WORK" "$HERE/results"
NAMES=("$@"); [[ ${#NAMES[@]} -eq 0 ]] && NAMES=($(cd "$HERE/mutants" && ls *.patch | sed 's/\.patch$//'))
port=${START_PORT:-7460}
# Stop a process this runner started, and the processes IT started: by pid, children first. Never by name (`pkill -f` reaches other agents' servers).
kill_tree() { local p=$1 c; for c in $(pgrep -P "$p" 2>/dev/null); do kill_tree "$c"; done; kill "$p" 2>/dev/null; return 0; }
for name in "${NAMES[@]}"; do
  port=$((port + 1)); dir="$WORK/$name"; out="$HERE/results/$name.txt"
  mkdir -p "$dir"; cp -R "$BASE/." "$dir/"
  # The name "pristine" applies no patch: the green record the red ones are measured against, same runner, same format.
  if [[ "$name" != pristine ]]; then
    (cd "$dir" && patch -p1 -s < "$HERE/mutants/$name.patch") || { echo "$name: patch failed" | tee "$out"; continue; }
  fi
  "$REPO/bin/serve-app.sh" "$dir" "$port" "$WORK/$name-work" > "$WORK/$name.serve.log" 2>&1 &
  spid=$!   # only the process THIS runner started is ever stopped (kill_tree below), never anything found by name
  for _ in $(seq 1 120); do grep -q "Now listening" "$WORK/$name.serve.log" 2>/dev/null && break; sleep 1; done
  if ! grep -q "Now listening" "$WORK/$name.serve.log"; then echo "$name: app did not start (build error?)" | tee "$out"; tail -5 "$WORK/$name.serve.log" >> "$out"; kill_tree "$spid"; continue; fi
  probe() { curl -ks -o /dev/null -m 5 -w '%{http_code}' "https://lakeforest.localhost:$port/api/staff/submissions" 2>/dev/null || true; }
  before="$(probe)"
  db=$(sed -n 's/^database \([a-z0-9_]*\),.*/\1/p' "$WORK/$name.serve.log" | head -1)
  raw="$WORK/$name.playwright.txt"
  (
    cd "$REPO/tests"
    export PORTICO_BASE_URL="https://lakeforest.localhost:$port" PORTICO_IGNORE_HTTPS_ERRORS=1 PORTICO_STRICT_SURFACES=1
    export DATABASE_URL="postgresql://${PGUSER:-postgres}:${PGPASSWORD:-x}@${PGHOST:-127.0.0.1}:${PGPORT:-5432}/$db"
    npx playwright test e2e/flows/f1-public-registration.spec.ts e2e/flows/f4-second-form-type.spec.ts e2e/flows/f6-screen-reader.spec.ts \
      --project=e2e --reporter=list --output="$WORK/$name-results" 2>&1
    npx playwright test --project=authz -g 'POST /register/\{key\} anonymous' --reporter=list --output="$WORK/$name-results-authz" 2>&1
  ) > "$raw"
  after="$(probe)"
  # A run during which the app stopped answering (somebody stopped it, it crashed) proves nothing: its red tests are the app being gone, not the mutant.
  # It is recorded as INVALID and must never be read as a caught mutant.
  if [[ "${before:-000}" == 000 || "${after:-000}" == 000 ]]; then
    { git -C "$REPO" rev-parse HEAD; echo "mutant $name; app: ${APP_REF:-unnamed export}"; echo "RUN INVALID: the app did not answer before ($before) or after ($after) the run; re-run it. This is not a result."; } > "$out"
    kill_tree "$spid"; echo "$name: RUN INVALID (app $before/$after)"; continue
  fi
  {
    git -C "$REPO" rev-parse HEAD   # first line of every record: the commit of the specs that ran (APP_REF names the app export they ran against)
    echo "mutant $name; app: ${APP_REF:-unnamed export}"
    # provenance: the sha256 of everything this record depends on, so a record can be tied to the exact files that produced it
    for f in tests/e2e/flows/f1-public-registration.spec.ts tests/e2e/flows/f4-second-form-type.spec.ts tests/e2e/flows/f6-screen-reader.spec.ts tests/authz/matrix.spec.ts \
             tests/fixtures/surfaces.ts tests/e2e/helpers.ts artifacts/w6/flows-contract-served/run-mutants.sh bin/serve-app.sh; do
      echo "sha256 $(shasum -a 256 "$REPO/$f" | cut -d' ' -f1)  $f"
    done
    if [[ "$name" != pristine ]]; then echo "sha256 $(shasum -a 256 "$HERE/mutants/$name.patch" | cut -d' ' -f1)  artifacts/w6/flows-contract-served/mutants/$name.patch"; fi
    grep -E "^\s+(✓|✘)" "$raw" | sed -E 's/ \([0-9.]+m?s\)//'
    echo
    echo "first error lines of each red test:"
    # Every red block explains itself, whatever matcher failed (followup-1 round 1, item 6): the first Error line(s), every Expected and Received line (up to six),
    # and the first six +/- diff lines (what a toEqual or toBe diff prints after its header). A block with none of those keeps its first non-blank line.
    awk 'function flush() { if (inb && shown == 0 && first != "") print "    " first }
         /^  [0-9]+\) \[/ { flush(); sub(/^  [0-9]+\) /, ""); print "FAIL " $0; err = 0; ex = 0; df = 0; shown = 0; first = ""; inb = 1; next }
         /^  [0-9]+ (failed|passed|skipped|flaky)/ { flush(); inb = 0; next }
         !inb { next }
         { l = $0; sub(/^ +/, "", l) }
         /^    Error:/ && err < 2 { print "    " l; err++; shown++; next }
         /^    (Expected|Received)/ && ex < 6 { print "    " l; ex++; shown++; next }
         /^    [+-] / && df < 6 { print "    " l; df++; shown++; next }
         NF > 0 && first == "" { first = l }
         END { flush() }' "$raw" | cut -c1-260
    echo
    grep -E "^\s+[0-9]+ (failed|passed|skipped)" "$raw"
  } | sed "s#$REPO#<repo>#g" > "$out"
  kill_tree "$spid"; sleep 1
  echo "$name: $(grep -c '✘' "$out") red, $(grep -c '✓' "$out") green"
done
