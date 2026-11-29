#!/usr/bin/env bash
# Mutation check for totp-replay.1's C# tests, proven on the 010 schema (branch w4/totp-replay-on-010). The e2e and provisioning pieces of .1 live only on the
# main-based branch (tests/E2eProvision, staff.js and tests/lib/totp.ts do not exist on w1.1e.2); this script covers the five mutants that do apply here.
#
#   artifacts/w4/totp-replay-on-010/scripts/mutants-1.sh <out dir, relative to the checkout>
#
# Same rules as the main-based artifacts/w4/totp-replay.1/scripts/mutants.sh: clean tree, a green control first, each mutant applied by exact-string
# replacement exactly once, KILLED only if the build succeeds and every named test fails, the file restored with `git checkout --` and the tree clean again.
# Not claimed: removing the endpoint's tenant check is NOT killed by the cross-tenant test (resolve_staff_login is scoped to the host's tenant and refuses
# first: two independent layers); the test proves the outcome, not each layer.
# Every log's first line is the head SHA. Logs are written only by committed scripts; never edit one by hand.
set -uo pipefail
OUTREL="${1:?out dir}"
cd "$(git rev-parse --show-toplevel)" || exit 2
[ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "tree is not clean; commit first" >&2; git status --short >&2; exit 2; }
OUT="$PWD/$OUTREL"; mkdir -p "$OUT"
HEAD_SHA=$(git rev-parse HEAD)
S=artifacts/w4/totp-replay-on-010/scripts
FILTER='FullyQualifiedName~StaffMfaStepReviewTests|FullyQualifiedName~StaffMfaStepTests|FullyQualifiedName~StaffMfaReplay|FullyQualifiedName~TotpTryVerify|FullyQualifiedName~MfaStepGuard'
ENDPOINT=src/Portico.Api/Features/Auth/StaffAuthEndpoints.cs
TOTP=src/Portico.Api/Infrastructure/Auth/TotpService.cs
LOGIN=tests/Portico.Api.Tests/Infrastructure/StaffLogin.cs
SUMMARY="$OUT/summary.log"
{ echo "$HEAD_SHA"; echo "dotnet filter: $FILTER"; } > "$SUMMARY"
restore() { git checkout -- "$ENDPOINT" "$TOTP" "$LOGIN"; }
trap restore EXIT

"$S/dotnet-run.sh" "$OUTREL/control.net.log" "$FILTER" > /dev/null || { echo "CONTROL FAILED: the focused C# tests are not green on the unmutated tree" | tee -a "$SUMMARY"; exit 1; }
echo "control (C#): green ($(grep -E '^\s+Passed: ' "$OUT/control.net.log" | tr -s ' '))" >> "$SUMMARY"

survivors=0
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
net_mutant() { # name file old new tests(comma separated)
  local name="$1" file="$2" old="$3" new="$4" tests="$5" missing="" t
  apply "$file" "$old" "$new" || { echo "$name: MUTANT DID NOT APPLY EXACTLY ONCE" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; }
  git diff -U0 -- "$file" > "$OUT/$name.diff"
  "$S/dotnet-run.sh" "$OUTREL/$name.net.log" "$FILTER" > /dev/null
  restore
  [ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "$name: TREE NOT RESTORED" | tee -a "$SUMMARY"; exit 3; }
  if grep -qE ' error CS[0-9]+' "$OUT/$name.net.log"; then echo "$name: DID NOT BUILD (not a kill)" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; fi
  IFS=',' read -ra want <<< "$tests"
  for t in "${want[@]}"; do grep -E "^\s+Failed .*$t" "$OUT/$name.net.log" > /dev/null || missing="$missing $t"; done
  grep -q '^exit: 0$' "$OUT/$name.net.log" && missing="$missing suite-stayed-green"
  if [ -z "$missing" ]; then echo "$name [net: $tests]: KILLED" | tee -a "$SUMMARY"; else echo "$name [net: $tests]: SURVIVED (expected failures not seen:$missing)" | tee -a "$SUMMARY"; survivors=$((survivors+1)); fi
}

net_mutant n1-a-replay-is-not-counted-towards-the-lockout "$ENDPOINT" \
  '                await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.MfaFailed, "replayed_code", ct);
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

echo "survivors: $survivors" | tee -a "$SUMMARY"
[ "$survivors" -eq 0 ]
