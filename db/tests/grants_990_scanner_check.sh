#!/usr/bin/env bash
# 990_role_grants.sql must apply (and apply TWICE more) on a cluster where portico_scanner already EXISTS, and must leave portico_scanner holding EXACTLY the
# functions the pin gives it (seventeen: 011's seven, 013's seven worker functions and three retention functions).
#
#   db/tests/grants_990_scanner_check.sh <database>
#
# <database> must already exist and be EMPTY, and portico_scanner must already exist in the cluster (an earlier run of the chain created it). Connection comes from the
# standard PG* env vars; superuser required.
# Found by W2 when migration 011 created the role: 990 appended the role name to its list of roles with an UNTYPED string literal
# (`roles || 'portico_scanner'`), which PostgreSQL reads as the text of an array when the other operand is text[], so the migration
# aborted. W1.1b fixed the line (array_append) and wrote this check, which runs on a cluster where the role already exists, exactly the state a later migration leaves, and requires the
# whole chain plus two more applications of 990 to succeed.
#
# REWRITTEN for the chain WITH 011 (it asserted zero scanner grants and zero pins, which is true only before 011): after the chain and the repeats,
#   * portico_scanner holds EXECUTE on exactly the definer functions role_execute_pin names for it (seventeen), in both directions (nothing extra, nothing missing);
#   * it holds EXECUTE on no definer function that is pinned to another role;
#   * and the pin has exactly those seventeen rows for it.
# portico_scanner is a CLUSTER-wide role, so this is a sequential shell check and not a suite (the mutation gate runs suites in parallel against clones of one
# cluster and must never see a role appear or vanish mid-run). Nothing here creates or drops the role.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
DBN="${1:?usage: grants_990_scanner_check.sh <empty database>}"
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -d "$DBN")
fail() { echo "GRANTS 990 SCANNER CHECK FAILED: $*" >&2; exit 1; }
q() { psql -X -At -d "$DBN" -c "$1"; }
quiet() { PGOPTIONS='-c client_min_messages=warning' "${PSQL[@]}" "$@" >/dev/null; }

# portico_scanner is a CLUSTER-wide role, and in both places this check runs (setup.sh, and CI after the migrations of the main database) an earlier migration run has ALREADY
# created it: that is the state this check exists to prove 990 survives. The role is therefore required, never created or dropped here (a create-and-drop path was
# unreachable in both callers, and a drop would have taken the role from every other database in the cluster).
[[ "$(psql -X -At -d postgres -c "select count(*) from pg_roles where rolname = 'portico_scanner'")" == 1 ]] \
  || fail "portico_scanner does not exist: run the migrations on another database of this cluster first (011 creates it); this check proves 990 with the role already present"

for f in db/migrations/*.sql; do quiet -f "$f" || fail "$f does not apply with portico_scanner present"; done
quiet -f db/migrations/990_role_grants.sql || fail "990 does not apply a second time with portico_scanner present"
quiet -f db/migrations/990_role_grants.sql || fail "990 does not apply a third time with portico_scanner present"

[[ "$(q "select count(*) from pg_roles where rolname = 'portico_scanner'")" == 1 ]] || fail "portico_scanner is gone"

pinned="$(q "select count(*) from role_execute_pin where role_name = 'portico_scanner'")"
[[ "$pinned" == 17 ]] || fail "the pin gives portico_scanner $pinned functions, not its seventeen (seven scan and sweep functions of 011, ten export functions of 013: seven worker, three retention)"

# both directions, against the pin itself
extra="$(q "select string_agg(p.oid::regprocedure::text, ', ' order by 1) from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where n.nspname = 'public' and p.prosecdef and has_function_privilege('portico_scanner', p.oid, 'execute')
              and p.oid::regprocedure::text not in (select signature from role_execute_pin where role_name = 'portico_scanner')")"
[[ -z "$extra" ]] || fail "portico_scanner can execute definer functions the pin does not give it: $extra"
missing="$(q "select string_agg(signature, ', ' order by signature) from role_execute_pin where role_name = 'portico_scanner'
              and not has_function_privilege('portico_scanner', to_regprocedure(signature), 'execute')")"
[[ -z "$missing" ]] || fail "portico_scanner cannot execute functions the pin gives it: $missing"
shared="$(q "select string_agg(signature, ', ' order by signature) from role_execute_pin where role_name <> 'portico_scanner'
             and has_function_privilege('portico_scanner', to_regprocedure(signature), 'execute')")"
[[ -z "$shared" ]] || fail "portico_scanner can execute functions pinned to another role: $shared"

echo "grants_990_scanner: the whole chain and 990 three times apply with portico_scanner present; it holds exactly its pinned seventeen and nothing else"
