#!/usr/bin/env bash
# Proves rollback_015_check.sh is not a rubber stamp: it must FAIL, and for the RIGHT reason, against
#   1. a 015_down.sql that keeps the definer's column grant (made here from the real down file by removing that one statement),
#   2. a 015_down.sql that leaves the function behind (the drop statement removed),
#   3. a 015_down.sql that wipes the stored TOTP steps (one statement added), and
#   4. a 990_before_015.sql that is not 990 minus the consume pin (made here from the real file by adding one pin line).
# The variants are generated from the real files at run time, so they cannot go stale; each is checked to differ from its original, so a change of wording in
# the real file that makes the edit a no-op fails HERE instead of quietly proving nothing. Each run builds its own database; CI runs this, setup.sh does not
# (setup.sh runs rollback_015_check.sh itself against the real files).
#
#   db/tests/rollback_015_deficient_check.sh <database-name-prefix>
# Connection comes from the standard PG* env vars; superuser required.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: rollback_015_deficient_check.sh <database-name-prefix>}"
fail() { echo "DEFICIENT ROLLBACK 015 CHECK FAILED: $*" >&2; exit 1; }
WORK="$(mktemp -d)"

run_variant() { # n, env var name, variant file, text the failure must contain, label
  local n="$1" var="$2" file="$3" want="$4" label="$5" db out status
  db="${PREFIX}_d$n"
  psql -X -q -c "create database $db" postgres || fail "could not create $db"
  out="$(env "$var=$file" bash db/tests/rollback_015_check.sh "$db" 2>&1)"; status=$?
  [[ $status -ne 0 ]] || fail "rollback_015_check.sh PASSED against: $label"
  grep -q -- "$want" <<< "$out" || fail "it failed against '$label', but not for the right reason (wanted: $want): $(head -c 400 <<< "$out")"
  echo "red as required: $label"
  psql -X -q -c "drop database if exists $db" postgres
}

# 1. the column grant is kept
GRANT_LINE="revoke update (mfa_last_used_step) on staff_user from portico_definer;"
grep -vF "$GRANT_LINE" db/rollback/015_down.sql > "$WORK/down_keeps_the_grant.sql"
cmp -s db/rollback/015_down.sql "$WORK/down_keeps_the_grant.sql" && fail "the revoke statement is not in 015_down.sql as written here ($GRANT_LINE): the variant would prove nothing"
run_variant 1 ROLLBACK_FILE_015 "$WORK/down_keeps_the_grant.sql" "is not the database before 015" "015_down that keeps the definer's column grant"

# 2. the function is left behind
DROP_LINE="drop function if exists consume_staff_mfa_step(uuid, uuid, bigint);"
grep -vF "$DROP_LINE" db/rollback/015_down.sql > "$WORK/down_leaves_the_function.sql"
cmp -s db/rollback/015_down.sql "$WORK/down_leaves_the_function.sql" && fail "the drop statement is not in 015_down.sql as written here ($DROP_LINE): the variant would prove nothing"
# Caught even earlier than the snapshot diff: with the function left behind, 990_before_015 (the old 990) refuses to apply, because 990 raises on a
# security-definer function that is neither pinned nor on its executable-by-nobody list.
run_variant 2 ROLLBACK_FILE_015 "$WORK/down_leaves_the_function.sql" "990_before_015.sql failed" "015_down that leaves the function behind"

# 3. the stored steps are wiped
sed 's/^commit;$/update staff_user set mfa_last_used_step = null;\ncommit;/' db/rollback/015_down.sql > "$WORK/down_wipes_the_steps.sql"
cmp -s db/rollback/015_down.sql "$WORK/down_wipes_the_steps.sql" && fail "015_down.sql has no 'commit;' line to add the wipe before: the variant would prove nothing"
run_variant 3 ROLLBACK_FILE_015 "$WORK/down_wipes_the_steps.sql" "the stored TOTP steps changed in the rollback" "015_down that wipes the stored TOTP steps"

# 4. a stale 990_before_015 (one pin the real 990 does not have)
awk '{print} /\[.portico_auth., .claim_business\(uuid,text\).\]/{print "    ['"'"'portico_auth'"'"', '"'"'a_pin_that_990_does_not_have()'"'"'],"}' db/rollback/990_before_015.sql > "$WORK/before_that_is_stale.sql"
cmp -s db/rollback/990_before_015.sql "$WORK/before_that_is_stale.sql" && fail "the stale variant is identical to 990_before_015.sql (the anchor line moved): it would prove nothing"
run_variant 4 BEFORE_FILE_015 "$WORK/before_that_is_stale.sql" "is stale: it is not db/migrations/990_role_grants.sql" "a stale 990_before_015"

echo "rollback_015_deficient: the check goes red, for the right reason, against all four deficient inputs (keeps the column grant, leaves the function, wipes the steps, stale 990_before_015)"
