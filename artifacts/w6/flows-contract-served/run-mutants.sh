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
for name in "${NAMES[@]}"; do
  port=$((port + 1)); dir="$WORK/$name"; out="$HERE/results/$name.txt"
  mkdir -p "$dir"; cp -R "$BASE/." "$dir/"
  # The name "pristine" applies no patch: the green record the red ones are measured against, same runner, same format.
  if [[ "$name" != pristine ]]; then
    (cd "$dir" && patch -p1 -s < "$HERE/mutants/$name.patch") || { echo "$name: patch failed" | tee "$out"; continue; }
  fi
  "$REPO/bin/serve-app.sh" "$dir" "$port" "$WORK/$name-work" > "$WORK/$name.serve.log" 2>&1 &
  for _ in $(seq 1 120); do grep -q "Now listening" "$WORK/$name.serve.log" 2>/dev/null && break; sleep 1; done
  if ! grep -q "Now listening" "$WORK/$name.serve.log"; then echo "$name: app did not start (build error?)" | tee "$out"; tail -5 "$WORK/$name.serve.log" >> "$out"; pkill -f "$WORK/$name/" 2>/dev/null; continue; fi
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
  {
    git -C "$REPO" rev-parse HEAD   # first line of every record: the commit of the specs that ran (APP_REF names the app export they ran against)
    echo "mutant $name; app: ${APP_REF:-unnamed export}"
    grep -E "^\s+(✓|✘)" "$raw" | sed -E 's/ \([0-9.]+m?s\)//'
    echo
    echo "first error lines of each red test:"
    # Per red test: the first three Error/Expected/Received lines. A toEqual error prints only "Error: expect(received).toEqual(expected)" and then a diff,
    # so after one the next 3 non-blank lines are kept too: the line that differs is in the record, not just the name of the matcher.
    awk '/^  [0-9]+\) \[/ { sub(/^  [0-9]+\) /, ""); print "FAIL " $0; n = 0; cap = 0; inb = 1; next }
         inb && cap > 0 && NF > 0 { sub(/^ +/, ""); print "      " $0; cap--; next }
         inb && /^    (Error:|Expected|Received)/ && n < 3 { l = $0; sub(/^ +/, "", l); print "    " l; n++; if (l ~ /toEqual|toStrictEqual/) cap = 3; next }
         /^  [0-9]+ (failed|passed)/ { inb = 0 }' "$raw" | cut -c1-260
    echo
    grep -E "^\s+[0-9]+ (failed|passed|skipped)" "$raw"
  } | sed "s#$REPO#<repo>#g" > "$out"
  pkill -f "$WORK/$name/src" 2>/dev/null; sleep 1
  echo "$name: $(grep -c '✘' "$out") red, $(grep -c '✓' "$out") green"
done
