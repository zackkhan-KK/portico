#!/usr/bin/env bash
# Mutation check for totp-replay.1. Each mutant breaks ONE thing the review asked to have proved, and the test that guards it must go red.
#
#   artifacts/w4/totp-replay.1/scripts/mutants.sh <out dir, relative to the checkout>
#
# Rules the script enforces on itself, so a mutant can not "die" for the wrong reason or "survive" vacuously:
#   - the tree must be clean (a log is evidence of a commit, not of a working copy);
#   - a CONTROL run of the unmutated tree must be green first, for each kind of mutant (the focused C# tests; the served e2e test);
#   - a mutant is applied by exact-string replacement and the script aborts that mutant unless exactly ONE occurrence was replaced;
#   - a mutant counts as KILLED only if the build succeeded and EVERY test named for it is among the failures;
#   - the mutated file is restored with `git checkout --` after each run and the tree must be clean again.
# Not claimed: removing the endpoint's tenant check is NOT killed by the cross-tenant test, because resolve_staff_login is scoped to the host's
# tenant and refuses first (two independent layers); the test proves the outcome, not each layer.
# Every log's first line is the head SHA. Logs are written only by committed scripts; never edit one by hand.
set -uo pipefail
OUTREL="${1:?out dir}"
cd "$(git rev-parse --show-toplevel)" || exit 2
[ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "tree is not clean; commit first" >&2; git status --short >&2; exit 2; }
OUT="$PWD/$OUTREL"; mkdir -p "$OUT"
HEAD_SHA=$(git rev-parse HEAD)
S=artifacts/w4/totp-replay.1/scripts
FILTER='FullyQualifiedName~StaffMfaStepReviewTests|FullyQualifiedName~StaffMfaStepTests|FullyQualifiedName~StaffMfaReplay|FullyQualifiedName~DemoProfileStepResetTests|FullyQualifiedName~TotpTryVerify'
ENDPOINT=src/Portico.Api/Features/Auth/StaffAuthEndpoints.cs
TOTP=src/Portico.Api/Infrastructure/Auth/TotpService.cs
LOGIN=tests/Portico.Api.Tests/Infrastructure/StaffLogin.cs
DEMO=tests/E2eProvision/DemoProfile.cs
PROV=tests/E2eProvision/Program.cs
STAFFJS=src/Portico.Api/Web/Assets/staff.js
SPEC=e2e/flows/f3-staff-review.spec.ts
SUMMARY="$OUT/summary.log"
{ echo "$HEAD_SHA"; echo "dotnet filter: $FILTER"; } > "$SUMMARY"
restore() { git checkout -- "$ENDPOINT" "$TOTP" "$LOGIN" "$DEMO" "$PROV" "$STAFFJS"; }
trap restore EXIT
PORT=7720
WORKROOT="/private/tmp/claude-501/totp1-mutants-$(date +%s)"

# controls
"$S/dotnet-run.sh" "$OUTREL/control.net.log" "$FILTER" > /dev/null || { echo "CONTROL FAILED: the focused C# tests are not green on the unmutated tree" | tee -a "$SUMMARY"; exit 1; }
echo "control (C#): green ($(grep -E '^\s+Passed: ' "$OUT/control.net.log" | tr -s ' '))" >> "$SUMMARY"
"$S/e2e-run.sh" "$OUTREL/control.e2e" $((PORT)) "$WORKROOT-control" "$SPEC" 'submitting the code twice' 1 > /dev/null 2>&1 || { echo "CONTROL FAILED: the served e2e test is not green on the unmutated tree" | tee -a "$SUMMARY"; exit 1; }
echo "control (e2e): green ($(grep -E '^\s+[0-9]+ passed' "$OUT/control.e2e/run.log" | tr -s ' '))" >> "$SUMMARY"

survivors=0; n=0
apply() { # file old new  -> exit 0 if replaced exactly once
  python3 - "$1" "$2" "$3" <<'PY'
import sys
f, old, new = sys.argv[1:4]
s = open(f).read()
if s.count(old) != 1:
    print(f"expected exactly one occurrence of {old!r} in {f}, found {s.count(old)}", file=sys.stderr); sys.exit(1)
open(f, "w").write(s.replace(old, new))
PY
}
verdict() { # name missing
  if [ -z "$2" ]; then echo "$1: KILLED" | tee -a "$SUMMARY"; else echo "$1: SURVIVED (expected failures not seen:$2)" | tee -a "$SUMMARY"; survivors=$((survivors+1)); fi
}
clean_or_die() { [ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "$1: TREE NOT RESTORED" | tee -a "$SUMMARY"; exit 3; }; }

net_mutant() { # name file old new tests(comma separated)
  local name="$1" file="$2" old="$3" new="$4" tests="$5" missing="" t
  apply "$file" "$old" "$new" || { echo "$name: MUTANT DID NOT APPLY EXACTLY ONCE" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; }
  git diff -U0 -- "$file" > "$OUT/$name.diff"
  "$S/dotnet-run.sh" "$OUTREL/$name.net.log" "$FILTER" > /dev/null
  restore; clean_or_die "$name"
  if grep -qE ' error CS[0-9]+' "$OUT/$name.net.log"; then echo "$name: DID NOT BUILD (not a kill)" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; fi
  IFS=',' read -ra want <<< "$tests"
  for t in "${want[@]}"; do grep -E "^\s+Failed .*$t" "$OUT/$name.net.log" > /dev/null || missing="$missing $t"; done
  grep -q '^exit: 0$' "$OUT/$name.net.log" && missing="$missing suite-stayed-green"
  verdict "$name [net: $tests]" "$missing"
}

e2e_mutant() { # name file old new grep(test title) expect(regex in run.log, or 'provision' for the provisioning proof)
  local name="$1" file="$2" old="$3" new="$4" grepx="$5" expect="$6" missing=""
  apply "$file" "$old" "$new" || { echo "$name: MUTANT DID NOT APPLY EXACTLY ONCE" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; }
  git diff -U0 -- "$file" > "$OUT/$name.diff"
  n=$((n+1))
  "$S/e2e-run.sh" "$OUTREL/$name.e2e" $((PORT+n)) "$WORKROOT-$n" "$SPEC" "$grepx" 1 > /dev/null 2>&1
  restore; clean_or_die "$name"
  if [ "$expect" = provision ]; then
    grep -q 'RESULT: PROVISIONING DID NOT CLEAR THE SPENT STEP' "$OUT/$name.e2e/provision.log" || missing="$missing provision-proof-did-not-fail"
  else
    grep -qE "$expect" "$OUT/$name.e2e/run.log" || missing="$missing /$expect/"
    grep -q '^exit: 0$' "$OUT/$name.e2e/run.log" && missing="$missing e2e-stayed-green"
  fi
  verdict "$name [e2e: $expect]" "$missing"
}

net_mutant n1-a-replay-is-not-counted-towards-the-lockout "$ENDPOINT" \
  '            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.MfaFailed, "replayed_code", ct);
' '' \
  'Replaying_one_code_up_to_the_limit_locks_the_account_and_the_next_attempt_gets_the_lock_response,A_replay_writes_one_system_audit_row_in_its_tenant_with_its_reason_and_no_sign_in_row'

net_mutant n2-the-replay-is-audited-under-the-wrong-reason "$ENDPOINT" \
  '"replayed_code"' '"wrong_code"' \
  'A_replay_writes_one_system_audit_row_in_its_tenant_with_its_reason_and_no_sign_in_row'

net_mutant n3-no-step-skew "$TOTP" \
  'private const int SkewSteps = 1;' 'private const int SkewSteps = 0;' \
  'A_first_sign_in_with_the_previous_steps_code_is_accepted_and_stores_that_step,Spending_the_next_steps_code_refuses_the_current_and_the_previous_steps_codes'

net_mutant n4-the-current-step-is-stored-not-the-matched-one "$TOTP" \
  'matchedStep = hit ? step : matchedStep;' 'matchedStep = current;' \
  'A_first_sign_in_with_the_previous_steps_code_is_accepted_and_stores_that_step'

net_mutant n5-the-CurrentCode-guard-is-off "$LOGIN" \
  'asked + 1) > 1)' 'asked + 1) > 99)' \
  'A_replay_account_refuses_a_second_CurrentCode'

net_mutant n6-the-demo-provisioner-keeps-the-spent-step "$DEMO" \
  'mfa_enrolled_at = now(), mfa_last_used_step = null, status' 'mfa_enrolled_at = now(), status' \
  'Provisioning_again_clears_the_spent_totp_step_with_the_old_secret'

e2e_mutant e1-staff-js-has-no-in-flight-guard "$STAFFJS" \
  '      if (verifying) return;
' '' \
  'submitting the code twice' 'Received: 2'

e2e_mutant e2-the-e2e-provisioner-keeps-the-spent-step "$PROV" \
  'mfa_enrolled_at = now(), mfa_last_used_step = null, status' 'mfa_enrolled_at = now(), status' \
  'submitting the code twice' provision

echo "survivors: $survivors" | tee -a "$SUMMARY"
[ "$survivors" -eq 0 ]
