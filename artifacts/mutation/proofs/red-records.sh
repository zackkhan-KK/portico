#!/usr/bin/env bash
# Red records: run proofs m (uuid case), k2 and k3 against an OLDER gate, to show what they catch.
#   - main's gate (git show main:db/tests/mutation_gate.sh): m-uuid is expected RED (no uuid normalisation, so the
#     kill is not confirmed => INFRA, exit 3). k2/k3 are expected to pass on main's gate (it already has the
#     function expected-state fix), so they are recorded as they are, not forced red.
#   - the gate from before the function fix (f64f7e8): k2 and k3 are the true red (INFRA, exit 3).
# Needs the standard PG* env vars (superuser, throwaway Postgres 16). Outputs: <proof>/red-*.txt
set -u
cd "$(dirname "$0")/../../.." || exit 99
P=artifacts/mutation/proofs
W="$(mktemp -d "${TMPDIR:-/tmp}/mg-red.XXXXXX")" || exit 99
STAMP="$W/stamp"; : > "$STAMP"; sleep 1
# an old gate must sit at <root>/db/tests/mutation_gate.sh next to the suites it runs
mkold() {  # mkold <ref> <dest>
  mkdir -p "$2/db/tests" "$2/db/seed" "$2/db/migrations" && cp db/migrations/*.sql "$2/db/migrations/" && cp db/tests/*_test.sql "$2/db/tests/" && cp db/seed/*.sql "$2/db/seed/" \
    && git show "$1:db/tests/mutation_gate.sh" > "$2/db/tests/mutation_gate.sh" && chmod +x "$2/db/tests/mutation_gate.sh" \
    && cp "$P"/*/fixture/*_test.sql "$2/db/tests/"   # fixture suites, for gates without --setup-file-relative lookup
}
mkold main "$W/main"; mkold f64f7e8 "$W/pre"
mig() { mkdir -p "$1" && cp db/migrations/*.sql "$2" "$1/"; }
mig "$W/mig-k2" $P/k2-function-no-search-path/fixture/009_proof_no_search_path.sql
mig "$W/mig-k3" $P/k3-function-two-settings/fixture/009_proof_two_settings.sql

run() {  # run <out-file> <gate> <args...>
  local out=$1; shift
  { echo "gate under test: $1 (sha256 $(shasum -a 256 "$1" | cut -d' ' -f1))"; echo "args: ${*:2}"; "$@"; echo "exit code: $?"; } > "$out" 2>&1
}
run $P/m-varying-fail/red-main-gate-uuid.txt   "$W/main/db/tests/mutation_gate.sh" --setup-file $P/m-varying-fail/fixture/setup-m-uuid.sh --only-policy contact_segment.staff_only --out-root "$W/o1"
run $P/k2-function-no-search-path/red-main-gate.txt "$W/main/db/tests/mutation_gate.sh" --migrations-dir "$W/mig-k2" --setup-file $P/k2-function-no-search-path/fixture/setup-k2.sh --only-function proof_nosp --out-root "$W/o2"
run $P/k3-function-two-settings/red-main-gate.txt   "$W/main/db/tests/mutation_gate.sh" --migrations-dir "$W/mig-k3" --setup-file $P/k3-function-two-settings/fixture/setup-k3.sh --only-function proof_two --out-root "$W/o3"
run $P/k2-function-no-search-path/red-pre-fix-gate-f64f7e8.txt "$W/pre/db/tests/mutation_gate.sh" --migrations-dir "$W/mig-k2" --setup-file $P/k2-function-no-search-path/fixture/setup-k2.sh --only-function proof_nosp --out-root "$W/o4"
run $P/k3-function-two-settings/red-pre-fix-gate-f64f7e8.txt   "$W/pre/db/tests/mutation_gate.sh" --migrations-dir "$W/mig-k3" --setup-file $P/k3-function-two-settings/fixture/setup-k3.sh --only-function proof_two --out-root "$W/o5"
for f in $P/m-varying-fail/red-main-gate-uuid.txt $P/k2-function-no-search-path/red-main-gate.txt $P/k3-function-two-settings/red-main-gate.txt \
         $P/k2-function-no-search-path/red-pre-fix-gate-f64f7e8.txt $P/k3-function-two-settings/red-pre-fix-gate-f64f7e8.txt; do
  export REPO="$(pwd)" T="$W" TMPD="${TMPDIR:-/tmp}"; perl -pi -e 's/\Q$ENV{REPO}\E/<repo>/g; s/\Q$ENV{T}\E/<tmp>/g; s/\Q$ENV{TMPD}\E/<tmp>/g; s#/(?:private/)?tmp/claude-\d+#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g' "$f"
  echo "$f: $(grep -E '^exit code' "$f")  $(grep -E 'killed|infra|INFRA' "$f" | grep -E '^==>' | head -1)"
done
