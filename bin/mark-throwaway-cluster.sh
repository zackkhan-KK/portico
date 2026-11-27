#!/usr/bin/env bash
# Marks the Postgres server that PG* points at as a throwaway, so the scripts that create databases and set role passwords (bin/throwaway-guard.sh lists them) will run on it.
#   PGHOST=127.0.0.1 PGPORT=... PGUSER=postgres PGPASSWORD=... bin/mark-throwaway-cluster.sh
# THIS IS THE SANCTIONED WAY TO MARK (see bin/throwaway-guard.sh): it marks only a FRESH cluster. A cluster that has a database besides postgres, template0 and template1, a user object, schema or
# function in the postgres database, an extension other than plpgsql, or a role other than the bootstrap superuser and the pg_* roles, is refused, so a server somebody has used, a port-forwarded
# production server, or a developer's own Postgres cannot be marked by mistake. It is not a barrier against a person: `comment on database postgres is '...'` by hand defeats it. A cluster that is
# already marked is left as it is (re-running this is harmless: a CI job and a wrapper may both call it). Run it only on a server you just created to be thrown away.
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/throwaway-guard.sh"
throwaway_refuse_unless_loopback
got="$(throwaway_read_marker)" || throwaway_refuse "cannot read the cluster at ${PGHOST}:${PGPORT:-5432} (${got%%$'\n'*})."
if [[ "$got" == "$THROWAWAY_CLUSTER_MARKER" ]]; then echo "already marked: ${PGHOST}:${PGPORT:-5432}"; exit 0; fi
problem="$(throwaway_freshness_problem)"
[[ -z "$problem" ]] || throwaway_refuse "the cluster at ${PGHOST}:${PGPORT:-5432} is not fresh: $problem. Only a server created to be thrown away is marked."
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "comment on database postgres is '$THROWAWAY_CLUSTER_MARKER'"
echo "marked ${PGHOST}:${PGPORT:-5432} as a throwaway cluster"
