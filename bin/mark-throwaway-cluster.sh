#!/usr/bin/env bash
# Marks the Postgres server that PG* points at as a throwaway, so the scripts that create databases and set role passwords (bin/throwaway-guard.sh lists them) will run on it.
#   PGHOST=127.0.0.1 PGPORT=... PGUSER=postgres PGPASSWORD=... bin/mark-throwaway-cluster.sh
# THIS IS THE CONTROL (see bin/throwaway-guard.sh): it marks only a FRESH cluster. A cluster that has any database besides postgres, template0 and template1, or any user table in the
# postgres database, is refused, so a server somebody has used, a port-forwarded production server, or a developer's own Postgres cannot be marked by mistake. A cluster that is
# already marked is left as it is (re-running this is harmless: a CI job and a wrapper may both call it). Run it only on a server you just created to be thrown away.
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/throwaway-guard.sh"
throwaway_refuse_unless_loopback
got="$(throwaway_read_marker)" || throwaway_refuse "cannot read the cluster at ${PGHOST}:${PGPORT:-5432} (${got%%$'\n'*})."
if [[ "$got" == "$THROWAWAY_CLUSTER_MARKER" ]]; then echo "already marked: ${PGHOST}:${PGPORT:-5432}"; exit 0; fi
extra="$(psql -X -At -d postgres -c "select string_agg(datname, ', ' order by datname) from pg_database where datname not in ('postgres', 'template0', 'template1')")"
[[ -z "$extra" ]] || throwaway_refuse "the cluster at ${PGHOST}:${PGPORT:-5432} is not fresh: it has databases besides postgres and the templates ($extra). Only a server created to be thrown away is marked."
tables="$(psql -X -At -d postgres -c "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind in ('r', 'p', 'v', 'm', 'S', 'f') and n.nspname not in ('pg_catalog', 'information_schema', 'pg_toast')")"
[[ "$tables" == 0 ]] || throwaway_refuse "the cluster at ${PGHOST}:${PGPORT:-5432} is not fresh: its postgres database has $tables user object(s)."
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "comment on database postgres is '$THROWAWAY_CLUSTER_MARKER'"
echo "marked ${PGHOST}:${PGPORT:-5432} as a throwaway cluster"
