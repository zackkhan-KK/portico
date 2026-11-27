#!/usr/bin/env bash
# Proves setup.sh handles the two login passwords safely, WITHOUT creating anything:
#   - it refuses to continue when PORTICO_AUTH_PASSWORD equals PORTICO_APP_PASSWORD (a leak of one connection string must not
#     be a leak of the other, or the role split is decoration);
#   - it says so when PORTICO_AUTH_PASSWORD is unset (sign-in will not work: the API refuses to start without ConnectionStrings:Auth);
#   - it never puts a password on a command line (argv is visible to every user of the host through ps).
# `setup.sh --check-env` validates the environment and exits; it touches no database.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
fail() { echo "SETUP ENV CHECK FAILED: $*" >&2; exit 1; }

# 1. equal passwords: refused, non-zero, and the message names both variables
out="$(PORTICO_APP_PASSWORD=same-secret PORTICO_AUTH_PASSWORD=same-secret timeout 20 ./setup.sh --check-env 2>&1)"; status=$?
[[ $status -ne 0 ]] || fail "equal passwords were accepted"
grep -q "PORTICO_AUTH_PASSWORD" <<< "$out" && grep -q "PORTICO_APP_PASSWORD" <<< "$out" || fail "the refusal does not name both variables: $out"
grep -q "same-secret" <<< "$out" && fail "the refusal printed the password"

# 2. different passwords: accepted
out="$(PORTICO_APP_PASSWORD=app-secret-1 PORTICO_AUTH_PASSWORD=auth-secret-2 timeout 20 ./setup.sh --check-env 2>&1)"; status=$?
[[ $status -eq 0 ]] || fail "distinct passwords were refused: $out"
grep -q "secret" <<< "$out" && fail "the check printed a password"

# 3. auth password unset: still allowed (a throwaway database needs no login), but loudly
out="$(env -u PORTICO_AUTH_PASSWORD PORTICO_APP_PASSWORD=app-secret-1 timeout 20 ./setup.sh --check-env 2>&1)"; status=$?
[[ $status -eq 0 ]] || fail "an unset PORTICO_AUTH_PASSWORD was refused (it should only warn): $out"
grep -qi "warning" <<< "$out" && grep -q "PORTICO_AUTH_PASSWORD" <<< "$out" || fail "no warning for an unset PORTICO_AUTH_PASSWORD: $out"

# 4. no password on any command line: setup.sh must not pass one through psql -v / argv
if grep -nE "psql[^|]*-v +pw=|-v +pw=\"?\\$" setup.sh; then fail "setup.sh passes a password with psql -v (visible in ps)"; fi

echo "setup_env: equal passwords refused, distinct accepted, an unset auth password warns, no password on argv"
