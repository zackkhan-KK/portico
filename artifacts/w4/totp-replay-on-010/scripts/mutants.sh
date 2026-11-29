#!/usr/bin/env bash
# Mutation check for 015 (the one-time TOTP step as a security-definer function). Each mutant breaks ONE thing in the committed code
# and the tests that guard that thing must go red. Testcontainers and sql-suite.sh each start (and remove) their own Postgres.
#
#   artifacts/w4/totp-replay-on-010/scripts/mutants.sh <out dir>
#
# Rules the script enforces on itself, so a mutant can not "die" for the wrong reason or "survive" vacuously:
#   - the tree must be clean (a log is evidence of a commit, not of a working copy);
#   - a CONTROL run of the unmutated tree must be green first (the SQL suite at its exact count, and the focused C# tests);
#   - a mutant is applied by exact-string replacement and the script aborts that mutant unless exactly ONE occurrence was replaced;
#   - a mutant counts as KILLED only if the build succeeded and EVERY expectation named for it is met: the SQL assertion label it must
#     fail on, and the C# tests it must fail (an empty expectation means "that side cannot see this mutant" and is not run);
#   - the mutated file is restored with `git checkout --` after each run and the tree must be clean again.
# Every log's first line is the head SHA. Logs are written only by this script; never edit one by hand.
set -uo pipefail
OUT="${1:?out dir}"
cd "$(git rev-parse --show-toplevel)" || exit 2
[ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "tree is not clean; commit first" >&2; git status --short >&2; exit 2; }
mkdir -p "$OUT"
HEAD_SHA=$(git rev-parse HEAD)
S=artifacts/w4/totp-replay-on-010/scripts
FILTER='FullyQualifiedName~MfaStepGuard|FullyQualifiedName~StaffMfaStep|FullyQualifiedName~StaffMfaReplay|FullyQualifiedName~TotpTryVerify'
MIG=db/migrations/015_staff_mfa_step.sql
GRANTS=db/migrations/990_role_grants.sql
ENDPOINT=src/Portico.Api/Features/Auth/StaffAuthEndpoints.cs
SUITE=db/tests/staff_mfa_step_015_test.sql
SUMMARY="$OUT/summary.log"
{ echo "$HEAD_SHA"; echo "dotnet filter: $FILTER"; } > "$SUMMARY"
restore() { git checkout -- "$MIG" "$GRANTS" "$ENDPOINT"; }
trap restore EXIT

# control
"$S/sql-suite.sh" "$OUT/control.sql.log" "$SUITE" 23 > /dev/null || { echo "CONTROL FAILED: the SQL suite is not green on the unmutated tree" | tee -a "$SUMMARY"; exit 1; }
"$S/dotnet-run.sh" "$OUT/control.net.log" "$FILTER" > /dev/null || { echo "CONTROL FAILED: the focused C# tests are not green on the unmutated tree" | tee -a "$SUMMARY"; exit 1; }
echo "control: green (SQL 23/23; $(grep -E '^\s+Passed: ' "$OUT/control.net.log" | tr -s ' '))" >> "$SUMMARY"

survivors=0
mutate() { # name file old new sql-expect-regex net-expect-tests(comma separated; substring match)
  local name="$1" file="$2" old="$3" new="$4" sqlx="$5" netx="$6" verdict="" t missing=""
  python3 - "$file" "$old" "$new" <<'PY' || { echo "$name: MUTANT DID NOT APPLY EXACTLY ONCE" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; }
import sys
f, old, new = sys.argv[1:4]
s = open(f).read()
if s.count(old) != 1:
    print(f"expected exactly one occurrence of {old!r} in {f}, found {s.count(old)}", file=sys.stderr); sys.exit(1)
open(f, "w").write(s.replace(old, new))
PY
  git diff -U0 -- "$file" > "$OUT/$name.diff"
  if [ -n "$sqlx" ]; then "$S/sql-suite.sh" "$OUT/$name.sql.log" "$SUITE" 23 > /dev/null; fi
  if [ -n "$netx" ]; then "$S/dotnet-run.sh" "$OUT/$name.net.log" "$FILTER" > /dev/null; fi
  restore
  [ -z "$(git status --porcelain | grep -v '^?? artifacts/')" ] || { echo "$name: TREE NOT RESTORED" | tee -a "$SUMMARY"; exit 3; }
  if [ -n "$netx" ] && grep -qE ' error CS[0-9]+' "$OUT/$name.net.log"; then echo "$name: DID NOT BUILD (not a kill)" | tee -a "$SUMMARY"; survivors=$((survivors+1)); return; fi
  if [ -n "$sqlx" ]; then
    grep -q '^MIGRATION FAILED' "$OUT/$name.sql.log" && missing="$missing sql:the-migration-did-not-apply"
    grep -qE "$sqlx" "$OUT/$name.sql.log" || missing="$missing sql:/$sqlx/"
    grep -q '^RESULT: GREEN' "$OUT/$name.sql.log" && missing="$missing sql:suite-stayed-green"
  fi
  if [ -n "$netx" ]; then
    IFS=',' read -ra want <<< "$netx"
    for t in "${want[@]}"; do grep -E "^\s+Failed .*$t" "$OUT/$name.net.log" > /dev/null || missing="$missing net:$t"; done
    grep -q '^exit: 0$' "$OUT/$name.net.log" && missing="$missing net:suite-stayed-green"
  fi
  if [ -z "$missing" ]; then verdict="KILLED by [sql ${sqlx:-n/a}; net ${netx:-n/a}]"; else verdict="SURVIVED (expected failures not seen:$missing)"; survivors=$((survivors+1)); fi
  echo "$name: $verdict" | tee -a "$SUMMARY"
}

mutate m1-drop-the-step-check "$MIG" \
  'if v_last is not null and p_step <= v_last then' 'if false and v_last is not null and p_step <= v_last then' \
  '\[M2\]' 'The_same_step_is_refused,A_lower_step_is_refused,Same_pending_cookie_and_same_code_cannot_be_verified_twice,Fresh_password_step_followed_by_an_already_used_code_is_rejected'

mutate m2-less-than-where-less-or-equal-is-needed "$MIG" \
  'p_step <= v_last' 'p_step < v_last' \
  '\[M2\]' 'The_same_step_is_refused,Same_pending_cookie_and_same_code_cannot_be_verified_twice,Fresh_password_step_followed_by_an_already_used_code_is_rejected'

mutate m3-drop-the-row-lock "$MIG" \
  '  where u.id = p_staff and u.tenant_id = p_tenant
  for update;' '  where u.id = p_staff and u.tenant_id = p_tenant;' \
  '' 'Two_concurrent_requests_with_one_step_cannot_both_be_accepted'

mutate m4-endpoint-ignores-the-guard "$ENDPOINT" \
  'switch (await TrySpendStepAsync(db, session.TenantId, email, user.Id, step, ct))' 'switch (await TrySpendStepAsync(db, session.TenantId, email, user.Id, step, ct) == StepOutcome.Replayed ? StepOutcome.Spent : StepOutcome.Spent)' \
  '' 'Same_pending_cookie_and_same_code_cannot_be_verified_twice,Fresh_password_step_followed_by_an_already_used_code_is_rejected'

mutate m5-drop-the-column-grant "$MIG" \
  'grant update (mfa_last_used_step) on staff_user to portico_definer;   -- consume_staff_mfa_step' '-- mutant: column grant dropped' \
  'permission denied|\[M1\]' 'A_first_step_is_accepted_and_stored'

mutate m6-drop-the-lock-timeout "$MIG" \
  "set lock_timeout = '3s'
" '' \
  '\[M12c\]' ''

mutate m7-drop-the-session-tenant-assertion "$MIG" \
  '  perform assert_session_tenant(p_tenant);
' '' \
  '\[M8\]' 'A_tenant_that_is_not_the_sessions_is_refused_with_42501_and_writes_nothing'

mutate m8-grant-the-column-to-the-sign-in-login "$MIG" \
  'grant update (mfa_last_used_step) on staff_user to portico_definer;   -- consume_staff_mfa_step' 'grant update (mfa_last_used_step) on staff_user to portico_definer, portico_auth;   -- consume_staff_mfa_step' \
  '\[M10b\]' 'The_sign_in_login_holds_no_table_privilege_on_staff_user_and_cannot_write_the_step_directly'

mutate m9-pin-the-function-for-the-request-path "$GRANTS" \
  "    ['portico_auth', 'consume_staff_mfa_step(uuid,uuid,bigint)']," "    ['portico_auth', 'consume_staff_mfa_step(uuid,uuid,bigint)'],
    ['portico_app',  'consume_staff_mfa_step(uuid,uuid,bigint)']," \
  '\[M11\]' ''

mutate m10-endpoint-does-not-handle-the-lock-timeout "$ENDPOINT" \
  'catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.LockNotAvailable    // 55P03: lock_timeout (015)' 'catch (PostgresException ex) when (false && ex.SqlState is PostgresErrorCodes.LockNotAvailable    // 55P03: lock_timeout (015)' \
  '' 'A_contended_staff_row_answers_like_a_wrong_code_and_does_not_spend_the_code'

mutate m11-the-spent-case-is-missing-from-the-switch "$ENDPOINT" \
  '            case StepOutcome.Spent:
                break;
' '' \
  '' 'The_next_code_is_accepted_after_one_was_spent,The_stored_step_is_the_step_of_the_code_that_was_used'

echo "survivors: $survivors" | tee -a "$SUMMARY"
[ "$survivors" -eq 0 ]
