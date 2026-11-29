#!/usr/bin/env bash
# Proves rollback_014_check.sh is not a rubber stamp: it must FAIL, and for the RIGHT reason, against
#   1. a 014_down.sql that does not burn the open reset links (made here from the real down file by removing that one statement), and
#   2. a 990_before_014.sql that is not 990 minus the reset pin (made here from the real file by adding one pin line).
# The variants are generated from the real files at run time, so they cannot go stale; each is checked to differ from its original, so a change of wording in the
# real file that makes the removal a no-op fails HERE instead of quietly proving nothing. Each run builds its own database; CI runs this, setup.sh does not
# (setup.sh runs rollback_014_check.sh itself against the real files).
#
#   db/tests/rollback_014_deficient_check.sh <database-name-prefix>
# Connection comes from the standard PG* env vars; superuser required.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
PREFIX="${1:?usage: rollback_014_deficient_check.sh <database-name-prefix>}"
fail() { echo "DEFICIENT ROLLBACK 014 CHECK FAILED: $*" >&2; exit 1; }
WORK="$(mktemp -d)"

# 1. no burn
BURN="update auth_token set consumed_at = now() where purpose = 'password_reset' and consumed_at is null;"
grep -vF "$BURN" db/rollback/014_down.sql > "$WORK/down_without_the_burn.sql"
cmp -s db/rollback/014_down.sql "$WORK/down_without_the_burn.sql" && fail "the burn statement is not in 014_down.sql as written here ($BURN): the variant would prove nothing"
db="${PREFIX}_d1"
psql -X -q -c "drop database if exists $db" postgres || fail "could not clear $db (a run that stopped early leaves its databases behind)"
psql -X -q -c "create database $db" postgres || fail "could not create $db"
out="$(ROLLBACK_FILE_014="$WORK/down_without_the_burn.sql" bash db/tests/rollback_014_check.sh "$db" 2>&1)"; status=$?
[[ $status -ne 0 ]] || fail "rollback_014_check.sh PASSED against a 014_down.sql that does not burn the open reset links"
grep -q "open password_reset token(s) remain after 014_down" <<< "$out" || fail "it failed against the no-burn down file, but not on the burn: $(head -c 300 <<< "$out")"
echo "red as required: 014_down without the burn"
psql -X -q -c "drop database if exists $db" postgres

# 2. a stale 990_before_014 (one pin the real 990 does not have)
awk '{print} /\[.portico_auth., .token_issue\(uuid,text,text,uuid,citext\).\]/{print "    ['"'"'portico_auth'"'"', '"'"'a_pin_that_990_does_not_have()'"'"'],"}' db/rollback/990_before_014.sql > "$WORK/before_that_is_stale.sql"
cmp -s db/rollback/990_before_014.sql "$WORK/before_that_is_stale.sql" && fail "the stale variant is identical to 990_before_014.sql (the anchor line moved): it would prove nothing"
db="${PREFIX}_d2"
psql -X -q -c "drop database if exists $db" postgres || fail "could not clear $db (a run that stopped early leaves its databases behind)"
psql -X -q -c "create database $db" postgres || fail "could not create $db"
out="$(BEFORE_FILE_014="$WORK/before_that_is_stale.sql" bash db/tests/rollback_014_check.sh "$db" 2>&1)"; status=$?
[[ $status -ne 0 ]] || fail "rollback_014_check.sh PASSED against a stale 990_before_014.sql"
grep -q "990_before_014.sql is stale\|is stale: it is not db/migrations/990_role_grants.sql" <<< "$out" || fail "it failed against the stale before-file, but not on the freshness diff: $(head -c 300 <<< "$out")"
echo "red as required: a stale 990_before_014"
psql -X -q -c "drop database if exists $db" postgres

echo "rollback_014_deficient: the check goes red against both deficient inputs (no burn, stale 990_before_014)"
