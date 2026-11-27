#!/usr/bin/env bash
# Marks the Postgres server that PG* points at as a throwaway, so bin/serve-app.sh will create databases and set role passwords on it (bin/throwaway-guard.sh says why).
#   PGHOST=127.0.0.1 PGPORT=... PGUSER=postgres PGPASSWORD=... bin/mark-throwaway-cluster.sh
# Run it ONLY on a server you just created to be thrown away (a `docker run --rm` postgres, the CI job's service container). It refuses anything but this machine; it cannot tell
# a throwaway from a server with real data on the same machine: that is the person's job, and the reason serve-app.sh does not mark the server itself.
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/throwaway-guard.sh"
throwaway_refuse_unless_loopback
psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "comment on database postgres is '$THROWAWAY_CLUSTER_MARKER'"
echo "marked ${PGHOST:-the local socket}:${PGPORT:-5432} as a throwaway cluster"
