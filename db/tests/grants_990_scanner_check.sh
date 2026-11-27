#!/usr/bin/env bash
# 990_role_grants.sql must apply (and apply TWICE) on a cluster where portico_scanner already EXISTS.
#
#   db/tests/grants_990_scanner_check.sh <database>
#
# <database> must already exist and be EMPTY. Connection comes from the standard PG* env vars; superuser required.
# Found by W2 when migration 011 created the role: 990 appended the role name to its list of roles with an UNTYPED string literal
# (`roles || 'portico_scanner'`), which PostgreSQL reads as the text of an array when the other operand is text[], so the migration
# aborted. It was latent on W1.1b only because nothing created the role yet. This check creates the role first, which is exactly
# the state a later migration leaves, and requires the whole chain plus a second application of 990 to succeed and to leave the
# pin and the role's privileges as designed.
#
# portico_scanner is a CLUSTER-wide role, so this is a sequential shell check and not a suite (the mutation gate runs suites in
# parallel against clones of one cluster and must never see a role appear mid-run). The role is dropped at the end only if this
# check created it.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: grants_990_scanner_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
fail() { echo "GRANTS 990 SCANNER CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }

created=0
if [[ "$(psql -X -At -d postgres -c "select count(*) from pg_roles where rolname = 'portico_scanner'")" == 0 ]]; then
  psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "create role portico_scanner nologin" || fail "could not create portico_scanner"
  created=1
fi
cleanup() { [[ "$created" == 1 ]] && psql -X -q -d postgres -c "drop role if exists portico_scanner" >/dev/null 2>&1 || true; }
trap cleanup EXIT

for f in db/migrations/*.sql; do quiet -f "$f" || fail "$f does not apply with portico_scanner present"; done
quiet -f db/migrations/990_role_grants.sql || fail "990 does not apply a second time with portico_scanner present"
quiet -f db/migrations/990_role_grants.sql || fail "990 does not apply a third time with portico_scanner present"

[[ "$(q "select count(*) from pg_roles where rolname = 'portico_scanner'")" == 1 ]] || fail "portico_scanner is gone"
[[ "$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_scanner', p.oid, 'execute')")" == 0 ]] \
  || fail "portico_scanner can execute a definer function that no pin grants it"
[[ "$(q "select count(*) from role_execute_pin where role_name = 'portico_scanner'")" == 0 ]] || fail "the pin names portico_scanner functions before any exist"

echo "grants_990_scanner: the whole chain and 990 three times apply with portico_scanner present; it holds no EXECUTE it was not pinned"
