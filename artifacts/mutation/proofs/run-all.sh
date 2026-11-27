#!/usr/bin/env bash
# Runs every mutation-gate proof (a-n, plus the interrupt proof l in INT and HUP form) and checks the
# exit code and one key line of each. Needs the standard PG* env vars (superuser, throwaway Postgres 16).
# Usage: artifacts/mutation/proofs/run-all.sh [proof-letters...]      e.g.  run-all.sh a b d e f
# Output: per-proof output.txt next to each proof, and a summary written to proofs/last-run.txt:
#         "<proof> <PASS|FAIL> exit=<n> gate-sha256=<..> repo=<sha>".
# A proof that was not run in this invocation is NOT reported; nothing here is claimed from memory.
set -u
cd "$(dirname "$0")/../../.." || exit 99
G=db/tests/mutation_gate.sh
P=artifacts/mutation/proofs
T="$(mktemp -d "${TMPDIR:-/tmp}/mg-proofs.XXXXXX")" || exit 99
SHA="$(git rev-parse --short HEAD)"
GSHA="$(shasum -a 256 "$G" | cut -d' ' -f1)"
WANT=("$@")
results=()

want() { [[ ${#WANT[@]} -eq 0 ]] && return 0; local x; for x in "${WANT[@]}"; do [[ "$x" == "$1" ]] && return 0; done; return 1; }
mig() {   # mig <dest> <fixture.sql>: migrations copy plus one extra migration
  mkdir -p "$1" && cp db/migrations/*.sql "$2" "$1/"
}
# check <proof> <want-exit> <grep-pattern-in-output.txt> -- <command...>   (runs from repo root; output kept)
check() {
  local id=$1 wexit=$2 pat=$3; shift 4
  local dir out rc status=PASS
  dir="$(ls -d $P/${id}-* | head -1)"; out="$dir/output.txt"
  "$@" > "$out" 2>&1; rc=$?
  [[ $rc -eq $wexit ]] || status=FAIL
  grep -Eq -- "$pat" "$out" || status=FAIL
  results+=("$id $status exit=$rc (wanted $wexit) pattern='$pat'")
  echo "proof $id: $status exit=$rc (wanted $wexit)"
}

if want a; then check a 2 'CONTROL FAILED' -- $G --setup-file $P/a-broken-control/fixture/setup-a.sh --out-root $P/a-broken-control; fi
if want b; then check b 0 'business.business_access.*suite=isolation|All mutants killed' -- $G --only-policy business.business_access --only-policy submission.submission_access --out-root $P/b-known-tested-policy; fi
if want c; then mig $T/mig-c $P/c-function-killed/fixture/008_proof_definer_owner.sql
  check c 0 'All mutants killed' -- $G --migrations-dir $T/mig-c --setup-file $P/c-function-killed/fixture/setup-c.sh --only-function resolve_tenant --out-root $P/c-function-killed; fi
if want d; then check d 3 'INFRA / GATE ERRORS' -- $G --setup-file $P/d-infra-not-killed/fixture/setup-d.sh --only-policy form_definition.form_definition_access --out-root $P/d-infra-not-killed; fi
if want e; then check e 3 'SUITES parse mismatch' -- $G --setup-file $P/e-suites-parse/fixture/setup-e.sh --out-root $P/e-suites-parse; fi
if want f; then check f 64 'no wildcards' -- $G --only-policy 'business.*' --only-policy tenant.tenant_staff_only --out-root $P/f-filter-validation; fi
if want g; then check g 3 'psql exit 3 without a FAIL assertion' -- $G --setup-file $P/g-boom-not-killed/fixture/setup-g.sh --only-policy contact_segment.staff_only --out-root $P/g-boom-not-killed; fi
if want h; then export MG_H_MARKER="$T/h-marker"
  check h 3 'kill did not reproduce' -- $G --setup-file $P/h-no-reproduce/fixture/setup-h.sh --only-policy contact_segment.staff_only --out-root $P/h-no-reproduce; fi
if want i; then mig $T/mig-i $P/i-non-public-schema/fixture/009_proof_other_schema.sql
  check i 3 'does not yet cover' -- $G --migrations-dir $T/mig-i --out-root $P/i-non-public-schema; fi
if want k; then mig $T/mig-k $P/k-function-extra-setting/fixture/008_proof_function_settings.sql
  check k 0 'All mutants killed' -- $G --migrations-dir $T/mig-k --setup-file $P/k-function-extra-setting/fixture/setup-k.sh --only-function proof_guarded --out-root $P/k-function-extra-setting; fi
if want k2; then mig $T/mig-k2 $P/k2-function-no-search-path/fixture/009_proof_no_search_path.sql
  check k2 0 'All mutants killed' -- $G --migrations-dir $T/mig-k2 --setup-file $P/k2-function-no-search-path/fixture/setup-k2.sh --only-function proof_nosp --out-root $P/k2-function-no-search-path; fi
if want k3; then mig $T/mig-k3 $P/k3-function-two-settings/fixture/009_proof_two_settings.sql
  check k3 0 'All mutants killed' -- $G --migrations-dir $T/mig-k3 --setup-file $P/k3-function-two-settings/fixture/setup-k3.sh --only-function proof_two --out-root $P/k3-function-two-settings; fi
if want m; then
  check m 3 'kill did not reproduce' -- $G --setup-file $P/m-varying-fail/fixture/setup-m-random.sh --only-policy contact_segment.staff_only --out-root $P/m-varying-fail/random
  cp "$P/m-varying-fail/output.txt" "$P/m-varying-fail/output-random.txt" 2>/dev/null
  check m 0 'All mutants killed' -- $G --setup-file $P/m-varying-fail/fixture/setup-m-uuid.sh --only-policy contact_segment.staff_only --out-root $P/m-varying-fail/uuid
  mv "$P/m-varying-fail/output.txt" "$P/m-varying-fail/output-uuid.txt" 2>/dev/null; fi
if want n; then export MG_N_MARKER="$T/n-marker"
  check n 0 'All mutants killed' -- $G --setup-file $P/n-fallthrough/fixture/setup-n.sh --only-policy contact_segment.staff_only --out-root $P/n-fallthrough
  d="$(ls -d $P/n-fallthrough/2*/ | tail -1)"
  if grep -q 'suite=steady_second' "$d/killed.txt" 2>/dev/null; then echo "proof n: killed.txt names suite steady_second"; else results+=("n FAIL killed.txt-does-not-name-steady_second"); echo "proof n: killed.txt does NOT name steady_second"; fi
fi
if want l; then
  for s in INT HUP; do
    out="$P/l-interrupt/output-$s.txt"; "$P/l-interrupt/run.sh" "$s" > "$out" 2>&1; rc=$?
    st=PASS; [[ $rc -eq 0 ]] || st=FAIL
    results+=("l-$s $st exit=$rc (wanted 0)"); echo "proof l-$s: $st"
  done
fi

{
  echo "# produced by $P/run-all.sh; repo $SHA, gate sha256 $GSHA, $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  printf '%s\n' "${results[@]}"
} > "$P/last-run.txt"
echo; cat "$P/last-run.txt"
for r in "${results[@]}"; do [[ "$(cut -d' ' -f2 <<< "$r")" == FAIL ]] && exit 1; done
exit 0
