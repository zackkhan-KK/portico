#!/usr/bin/env bash
# Mutation check for the TOTP one-time-use rule. Each mutant breaks ONE thing in the committed fix and the targeted tests
# must go red on the tests that guard that thing. Testcontainers starts (and removes) its own Postgres.
#
#   artifacts/w4/totp-replay/scripts/mutants.sh <out dir>
#
# Rules the script enforces on itself, so a mutant can not "die" for the wrong reason or "survive" vacuously:
#   - the tree must be clean (a log is evidence of a commit, not of a working copy);
#   - a CONTROL run of the unmutated tree must be green first;
#   - a mutant is applied by exact-string replacement and the script aborts unless exactly ONE occurrence was replaced;
#   - a mutant counts as KILLED only if the build succeeded and every test named for it is among the failures
#     (a compile error or an unrelated failure is not a kill);
#   - the mutated file is restored with `git checkout --` after each run and the tree must be clean again.
# Every log's first line is the head SHA. Logs are written only by this script; never edit one by hand.
set -uo pipefail
OUT="${1:?out dir}"
cd "$(git rev-parse --show-toplevel)" || exit 2
[ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "tree is not clean; commit first" >&2; git status --short >&2; exit 2; }
mkdir -p "$OUT"
HEAD_SHA=$(git rev-parse HEAD)
FILTER='FullyQualifiedName~StaffMfaReplay|FullyQualifiedName~StaffMfaStep|FullyQualifiedName~MfaStepGuard|FullyQualifiedName~TotpTryVerify'
GUARD=src/Portico.Api/Infrastructure/Auth/MfaStepGuard.cs
ENDPOINT=src/Portico.Api/Features/Auth/StaffAuthEndpoints.cs
SUMMARY="$OUT/summary.log"
{ echo "$HEAD_SHA"; echo "filter: $FILTER"; } > "$SUMMARY"
restore() { git checkout -- "$GUARD" "$ENDPOINT"; }
trap restore EXIT

run_tests() { # $1 log
  { echo "$HEAD_SHA"; echo "mutant: $2"; echo "$3"; dotnet test tests/Portico.Api.Tests --filter "$FILTER" --logger "console;verbosity=normal" 2>&1; echo "exit: $?"; } > "$1"
}

# control
run_tests "$OUT/control.log" "none (control)" "the unmutated tree must be green"
if ! grep -q '^exit: 0$' "$OUT/control.log" || grep -qE '^\s+Failed ' "$OUT/control.log"; then
  echo "CONTROL FAILED: the unmutated tree is not green" | tee -a "$SUMMARY"; exit 1
fi
echo "control: green ($(grep -E '^\s+Passed: ' "$OUT/control.log" | tr -s ' '))" >> "$SUMMARY"

survivors=0
mutate() { # name file old new expected-tests(comma separated, substring match)
  local name="$1" file="$2" old="$3" new="$4" expect="$5" log="$OUT/$1.log"
  python3 - "$file" "$old" "$new" <<'PY' || { echo "$name: MUTANT DID NOT APPLY EXACTLY ONCE" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; }
import sys
f, old, new = sys.argv[1:4]
s = open(f).read()
if s.count(old) != 1:
    print(f"expected exactly one occurrence of {old!r} in {f}, found {s.count(old)}", file=sys.stderr); sys.exit(1)
open(f, "w").write(s.replace(old, new))
PY
  run_tests "$log" "$name" "diff applied:
$(git diff -U0 -- "$file" | tail -n +5)"
  restore
  [ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "$name: TREE NOT RESTORED" | tee -a "$SUMMARY"; exit 3; }
  if grep -qE ' error CS[0-9]+' "$log"; then echo "$name: DID NOT BUILD (not a kill)" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; fi
  local missing="" t
  IFS=',' read -ra want <<< "$expect"
  for t in "${want[@]}"; do grep -E "^\s+Failed .*$t" "$log" >/dev/null || missing="$missing $t"; done
  if [ -z "$missing" ] && ! grep -q '^exit: 0$' "$log"; then
    echo "$name: KILLED by [$expect]; failed tests: $(grep -cE '^\s+Failed ' "$log")" | tee -a "$SUMMARY"
  else
    echo "$name: SURVIVED (expected failures not seen:$missing)" | tee -a "$SUMMARY"; survivors=$((survivors+1))
  fi
}

mutate m1-drop-the-step-check "$GUARD" \
  'if (last is not null && step <= last) return false;' '/* mutant: step check dropped */' \
  'The_same_step_is_refused,A_lower_step_is_refused,Same_pending_cookie_and_same_code_cannot_be_verified_twice,Fresh_password_step_followed_by_an_already_used_code_is_rejected,A_code_from_an_earlier_step_is_refused'

mutate m2-less-than-where-less-or-equal-is-needed "$GUARD" \
  'step <= last' 'step < last' \
  'The_same_step_is_refused,Same_pending_cookie_and_same_code_cannot_be_verified_twice,Fresh_password_step_followed_by_an_already_used_code_is_rejected'

mutate m3-drop-the-row-lock "$GUARD" \
  'tenant_id = @tenantId for update' 'tenant_id = @tenantId' \
  'Two_concurrent_requests_with_one_step_cannot_both_be_accepted'

mutate m4-endpoint-ignores-the-guard "$ENDPOINT" \
  'if (!await db.TryConsumeMfaStepAsync(session.TenantId, user.Id, step, ct))' 'if (await db.TryConsumeMfaStepAsync(session.TenantId, user.Id, step, ct) && false)' \
  'Same_pending_cookie_and_same_code_cannot_be_verified_twice,Fresh_password_step_followed_by_an_already_used_code_is_rejected'

echo "survivors: $survivors" | tee -a "$SUMMARY"
[ "$survivors" -eq 0 ]
