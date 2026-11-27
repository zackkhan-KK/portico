#!/usr/bin/env bash
# Runs the mutation-gate proofs and checks, for each, the exit code, one key line of its output and, where
# the claim is "this suite killed it", the newest run's killed.txt.
# Needs the standard PG* env vars (superuser, throwaway Postgres 16).
#
# Usage: artifacts/mutation/proofs/run-all.sh [proof-ids...]
#   ids: a b c d e f f-rf g h i k k2 k3 m n o l      (no ids = all). An unknown id exits 64.
# Output: <proof>/output*.txt, <proof>/<out-root>/<run>/ (gate run dir), proofs/last-run.txt, and the block
#         between the authoritative-runs markers in proofs/README.md. Both are rewritten on every full run.
# Only proofs run in this invocation are reported; nothing here is claimed from memory.
# Each report line:  <id> <PASS|FAIL> exit=<n> (wanted <m>) pattern='..' [killed='..'] run=<run dir>
# Absolute local paths (repository, temp dir, home) are replaced in every file this run wrote.
# Exit: 0 all checks PASS; 1 at least one FAIL; 64 unknown id.
set -u
cd "$(dirname "$0")/../../.." || exit 99
REPO="$(pwd)"
G=db/tests/mutation_gate.sh
P=artifacts/mutation/proofs
KNOWN=(a b c d e f f-rf g h i k k2 k3 m n o l)
WANT=("$@")
for w in ${WANT[@]+"${WANT[@]}"}; do
  ok=0; for k in "${KNOWN[@]}"; do [[ "$k" == "$w" ]] && ok=1; done
  [[ $ok -eq 1 ]] || { echo "unknown proof id: $w (known: ${KNOWN[*]})" >&2; exit 64; }
done
T="$(mktemp -d "${TMPDIR:-/tmp}/mg-proofs.XXXXXX")" || exit 99
STAMP="$T/stamp"; : > "$STAMP"; sleep 1
SHA="$(git rev-parse --short HEAD)"
GSHA="$(shasum -a 256 "$G" | cut -d' ' -f1)"
RSHA="$(shasum -a 256 "$0" | cut -d' ' -f1)"
results=()

want() { [[ ${#WANT[@]} -eq 0 ]] && return 0; local x; for x in "${WANT[@]}"; do [[ "$x" == "$1" ]] && return 0; done; return 1; }
mig() { mkdir -p "$1" && cp db/migrations/*.sql "$2" "$1/"; }   # migrations copy plus one extra migration
newest() { ls -d "$1"/2*/ 2>/dev/null | sort | tail -1 | sed 's#/$##'; }   # newest gate run dir under an out-root

# check <id> <proof-dir> <out-root> <want-exit> <output-pattern> -- <command...>
# env: OUTF (output file name, default output.txt), KILLED (pattern that must be in the newest run's killed.txt)
check() {
  local id=$1 dir=$2 root=$3 wexit=$4 pat=$5; shift 6
  local out="$dir/${OUTF:-output.txt}" rc status=PASS run kmsg=""
  "$@" > "$out" 2>&1; rc=$?
  [[ $rc -eq $wexit ]] || status=FAIL
  grep -Eq -- "$pat" "$out" || status=FAIL
  run="$(newest "$root")"
  if [[ -n "${KILLED:-}" ]]; then
    kmsg=" killed='$KILLED'"
    { [[ -n "$run" ]] && grep -q -- "$KILLED" "$run/killed.txt" 2>/dev/null; } || status=FAIL
  fi
  results+=("$id $status exit=$rc (wanted $wexit) pattern='$pat'$kmsg run=${run:-$out}")
  echo "proof $id: $status exit=$rc (wanted $wexit)"
}

if want a; then check a $P/a-broken-control $P/a-broken-control 2 'CONTROL FAILED' -- $G --setup-file $P/a-broken-control/fixture/setup-a.sh --out-root $P/a-broken-control; fi
if want b; then KILLED='suite=isolation' check b $P/b-known-tested-policy $P/b-known-tested-policy 0 'All mutants killed' -- $G --only-policy business.business_access --only-policy submission.submission_select --out-root $P/b-known-tested-policy; fi
if want c; then mig $T/mig-c $P/c-function-killed/fixture/008_proof_definer_owner.sql
  KILLED='suite=definer_owner_proof' check c $P/c-function-killed $P/c-function-killed 0 'All mutants killed' -- $G --migrations-dir $T/mig-c --setup-file $P/c-function-killed/fixture/setup-c.sh --only-function resolve_tenant --out-root $P/c-function-killed; fi
if want d; then check d $P/d-infra-not-killed $P/d-infra-not-killed 3 'INFRA / GATE ERRORS' -- $G --setup-file $P/d-infra-not-killed/fixture/setup-d.sh --only-policy form_definition.form_definition_access --out-root $P/d-infra-not-killed; fi
if want e; then check e $P/e-suites-parse $P/e-suites-parse 3 'SUITES parse mismatch' -- $G --setup-file $P/e-suites-parse/fixture/setup-e.sh --out-root $P/e-suites-parse; fi
if want f; then check f $P/f-filter-validation $P/f-filter-validation 64 'no wildcards' -- $G --only-policy 'business.*' --only-policy tenant.tenant_staff_only --out-root $P/f-filter-validation; fi
if want f-rf; then OUTF=require-full-output.txt check f-rf $P/f-filter-validation $P/f-filter-validation 64 '--require-full given together with --only' -- $G --require-full --only-policy tenant.tenant_staff_only --out-root $P/f-filter-validation; fi
if want g; then check g $P/g-boom-not-killed $P/g-boom-not-killed 3 'psql exit 3 without a FAIL assertion' -- $G --setup-file $P/g-boom-not-killed/fixture/setup-g.sh --only-policy contact_segment.staff_only --out-root $P/g-boom-not-killed; fi
if want h; then export MG_H_MARKER="$T/h-marker"
  check h $P/h-no-reproduce $P/h-no-reproduce 3 'kill did not reproduce' -- $G --setup-file $P/h-no-reproduce/fixture/setup-h.sh --only-policy contact_segment.staff_only --out-root $P/h-no-reproduce; fi
if want i; then mig $T/mig-i $P/i-non-public-schema/fixture/009_proof_other_schema.sql
  check i $P/i-non-public-schema $P/i-non-public-schema 3 'does not yet cover' -- $G --migrations-dir $T/mig-i --out-root $P/i-non-public-schema; fi
if want k; then mig $T/mig-k $P/k-function-extra-setting/fixture/008_proof_function_settings.sql
  KILLED='suite=function_settings_proof' check k $P/k-function-extra-setting $P/k-function-extra-setting 0 'All mutants killed' -- $G --migrations-dir $T/mig-k --setup-file $P/k-function-extra-setting/fixture/setup-k.sh --only-function proof_guarded --out-root $P/k-function-extra-setting; fi
if want k2; then mig $T/mig-k2 $P/k2-function-no-search-path/fixture/009_proof_no_search_path.sql
  KILLED='suite=no_search_path_proof' check k2 $P/k2-function-no-search-path $P/k2-function-no-search-path 0 'All mutants killed' -- $G --migrations-dir $T/mig-k2 --setup-file $P/k2-function-no-search-path/fixture/setup-k2.sh --only-function proof_nosp --out-root $P/k2-function-no-search-path; fi
if want k3; then mig $T/mig-k3 $P/k3-function-two-settings/fixture/009_proof_two_settings.sql
  KILLED='suite=two_settings_proof' check k3 $P/k3-function-two-settings $P/k3-function-two-settings 0 'All mutants killed' -- $G --migrations-dir $T/mig-k3 --setup-file $P/k3-function-two-settings/fixture/setup-k3.sh --only-function proof_two --out-root $P/k3-function-two-settings; fi
if want m; then
  OUTF=output-random.txt check m-random $P/m-varying-fail $P/m-varying-fail/random 3 'kill did not reproduce' -- $G --setup-file $P/m-varying-fail/fixture/setup-m-random.sh --only-policy contact_segment.staff_only --out-root $P/m-varying-fail/random
  OUTF=output-uuid.txt KILLED='suite=varying_uuid' check m-uuid $P/m-varying-fail $P/m-varying-fail/uuid 0 'All mutants killed' -- $G --setup-file $P/m-varying-fail/fixture/setup-m-uuid.sh --only-policy contact_segment.staff_only --out-root $P/m-varying-fail/uuid; fi
if want n; then export MG_N_MARKER="$T/n-marker"
  KILLED='suite=steady_second' check n $P/n-fallthrough $P/n-fallthrough 0 'All mutants killed' -- $G --setup-file $P/n-fallthrough/fixture/setup-n.sh --only-policy contact_segment.staff_only --out-root $P/n-fallthrough; fi
if want o; then
  # Grant classes E (execute), W (table write), R (role bypassrls), D (trigger drop). See o-grants/README section in proofs/README.md.
  O=$P/o-grants; OF=$O/fixture
  check o-exec-survivor $O/exec-survivor $O/exec-survivor 1 'SURVIVORS \(1\)' -- $G --only-grant 'resolve_tenant(text) to public' --out-root $O/exec-survivor
  KILLED='suite=grant_exec_proof' check o-exec-killed $O/exec-killed $O/exec-killed 0 'All mutants killed' -- $G --setup-file $OF/setup-o-exec.sh --only-grant 'resolve_tenant(text) to public' --out-root $O/exec-killed
  check o-trigger-survivor $O/trigger-survivor $O/trigger-survivor 1 'SURVIVORS \(1\)' -- $G --setup-file $OF/setup-o-trigger-before.sh --only-grant 'business_touch on business' --out-root $O/trigger-survivor
  KILLED='suite=write_split_009' check o-trigger-killed $O/trigger-killed $O/trigger-killed 0 'All mutants killed' -- $G --only-grant 'business_touch on business' --out-root $O/trigger-killed
  KILLED='suite=security_003' check o-table-killed $O/w-killed $O/w-killed 0 'All mutants killed' -- $G --only-grant 'update on audit_event to portico_app' --only-grant 'delete on business to portico_app' --out-root $O/w-killed
  KILLED='suite=isolation' check o-role-killed $O/r-killed $O/r-killed 0 'All mutants killed' -- $G --only-grant portico_app --only-grant portico_definer --out-root $O/r-killed
  OUTF=roles-after-r.txt check o-role-restored $O/r-killed $O/none 0 'ROLES CLEAN' -- $O/roles-clean.sh
  check o-infra $O/boom-infra $O/boom-infra 3 'psql exit 3 without a FAIL assertion' -- $G --setup-file $OF/setup-o-boom.sh --only-grant 'resolve_tenant(text) to public' --out-root $O/boom-infra
  check o-varying $O/varying-coinflip $O/varying-coinflip 3 'kill did not reproduce' -- $G --setup-file $OF/setup-o-varying.sh --only-grant 'resolve_tenant(text) to public' --out-root $O/varying-coinflip
  for s in INT HUP; do
    out="$O/output-interrupt-$s.txt"; "$O/interrupt-r.sh" "$s" > "$out" 2>&1; rc=$?
    st=PASS; [[ $rc -eq 0 ]] || st=FAIL
    grep -q 'GRANT INTERRUPT PROOF: PASS' "$out" || st=FAIL
    results+=("o-interrupt-$s $st exit=$rc (wanted 0) pattern='GRANT INTERRUPT PROOF: PASS' run=$out"); echo "proof o-interrupt-$s: $st"
  done
  out="$O/output-red-norestore.txt"; "$O/red-norestore.sh" > "$out" 2>&1; rc=$?
  st=PASS; [[ $rc -eq 0 ]] || st=FAIL
  grep -q 'RED RECORD: PASS' "$out" || st=FAIL
  results+=("o-red-norestore $st exit=$rc (wanted 0) pattern='RED RECORD: PASS' run=$out"); echo "proof o-red-norestore: $st"
fi
if want l; then
  for s in INT HUP; do
    out="$P/l-interrupt/output-$s.txt"; "$P/l-interrupt/run.sh" "$s" > "$out" 2>&1; rc=$?
    st=PASS; [[ $rc -eq 0 ]] || st=FAIL
    grep -q 'INTERRUPT PROOF: PASS' "$out" || st=FAIL
    results+=("l-$s $st exit=$rc (wanted 0) pattern='INTERRUPT PROOF: PASS' run=$out"); echo "proof l-$s: $st"
  done
fi

{
  echo "# produced by $P/run-all.sh (sha256 $RSHA); repo $SHA, gate sha256 $GSHA, $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  printf '%s\n' ${results[@]+"${results[@]}"}
} > "$P/last-run.txt"

# README: authoritative run per proof, regenerated between the markers
if [[ ${#results[@]} -gt 0 ]] && grep -q '<!-- authoritative-runs:begin -->' "$P/README.md"; then
  blk="$T/block.md"
  {
    echo '<!-- authoritative-runs:begin -->'
    echo "Generated by run-all.sh: repo \`$SHA\`, gate sha256 \`$GSHA\`, run-all.sh sha256 \`$RSHA\`."
    echo
    echo '| proof | result | authoritative run |'
    echo '|---|---|---|'
    for r in ${results[@]+"${results[@]}"}; do
      id="${r%% *}"; rest="${r#* }"; st="${rest%% *}"; run="${r##*run=}"
      echo "| $id | $st | \`${run#$P/}\` |"
    done
    echo '<!-- authoritative-runs:end -->'
  } > "$blk"
  BLK="$blk" perl -0pi -e 'BEGIN{local $/; open F, "<", $ENV{BLK}; $b = <F>; close F; chomp $b} s/<!-- authoritative-runs:begin -->.*?<!-- authoritative-runs:end -->/$b/s' "$P/README.md"
fi

# strip absolute local paths from every file this run wrote
# The substitutions need non-empty values: an empty \Q\E matches between every character and wrecks the files.
export REPO T TMPD="${TMPDIR:-/tmp}"
[[ -n "$REPO" && -n "$T" && -n "$TMPD" ]] || { echo "refusing to sanitise: empty path variable" >&2; exit 99; }
find "$P" -type f -newer "$STAMP" \( -name '*.txt' -o -name '*.md' -o -name '*.log' -o -name '*.tsv' -o -name '*.sql' \) -print0 \
  | xargs -0 perl -pi -e 's/\Q$ENV{REPO}\E/<repo>/g; s/\Q$ENV{T}\E/<tmp>/g; s/\Q$ENV{TMPD}\E/<tmp>/g; s#/(?:private/)?tmp/claude-\d+#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g'

echo; cat "$P/last-run.txt"
for r in ${results[@]+"${results[@]}"}; do [[ "$(cut -d' ' -f2 <<< "$r")" == FAIL ]] && exit 1; done
exit 0
