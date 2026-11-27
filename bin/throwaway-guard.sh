#!/usr/bin/env bash
# Sourced by bin/serve-app.sh and bin/mark-throwaway-cluster.sh. It is the refusal that stops a script which CREATES DATABASES and SETS ROLE PASSWORDS from doing so on a server that is
# not a throwaway (the W4 incident: a test rig pointed at a database that held real data). The same rule as tests/scripts/e2e-local.sh and tests/E2eProvision, in two parts:
#
#   1. throwaway_refuse_unless_loopback   the connection is to THIS machine: PGHOST unset or empty (libpq's default, a unix socket), a unix socket directory (/...), 127.0.0.1, localhost
#                                         or ::1, and nothing that could send the connection elsewhere: a PGHOSTADDR that is not loopback, a PGSERVICE or PGSERVICEFILE (a service file names
#                                         any host). A list of hosts ("127.0.0.1,db.example.com") matches none of these and is refused. This part makes no connection and runs no SQL.
#   2. throwaway_refuse_unless_marked     the CLUSTER carries the marker: the comment 'portico:e2e-throwaway-cluster' on its `postgres` database. Whoever creates a throwaway server puts it
#                                         there (bin/mark-throwaway-cluster.sh, one `docker exec`, or the CI job's own step); a server that was not made to be thrown away does not have it. It is
#                                         read with one SELECT. If it cannot be read, or is not exactly that, the script stops before the first `create database` or `alter role`.
#
# No environment variable, flag or argument overrides either part. (A marker that a script sets on whatever server it is pointed at is not a marker: bin/mark-throwaway-cluster.sh
# applies part 1 and is run by a person or a job that just made the server.)
THROWAWAY_CLUSTER_MARKER='portico:e2e-throwaway-cluster'

throwaway_refuse() { echo "Refusing: $*" >&2; exit 2; }

throwaway_is_loopback() {
  case "$1" in
    ""|/*|127.0.0.1|localhost|::1) return 0 ;;
    *) return 1 ;;
  esac
}

throwaway_refuse_unless_loopback() {
  throwaway_is_loopback "${PGHOST:-}" || throwaway_refuse "PGHOST '${PGHOST}' is not this machine (a loopback address, localhost or a unix socket directory only). This script creates databases and sets role passwords."
  if [[ -n "${PGHOSTADDR:-}" ]]; then
    throwaway_is_loopback "$PGHOSTADDR" || throwaway_refuse "PGHOSTADDR '$PGHOSTADDR' is not this machine: libpq connects to it whatever PGHOST says."
  fi
  [[ -z "${PGSERVICE:-}" && -z "${PGSERVICEFILE:-}" ]] || throwaway_refuse "PGSERVICE / PGSERVICEFILE are set: a service file can name any host, so this script does not use one."
}

throwaway_refuse_unless_marked() {
  local got
  got="$(psql -X -At -d postgres -c "select coalesce(shobj_description(oid, 'pg_database'), '') from pg_database where datname = 'postgres'" 2>&1)" \
    || throwaway_refuse "cannot read the marker on the cluster at ${PGHOST:-the local socket}:${PGPORT:-5432} (${got%%$'\n'*})."
  [[ "$got" == "$THROWAWAY_CLUSTER_MARKER" ]] || throwaway_refuse "the cluster at ${PGHOST:-the local socket}:${PGPORT:-5432} is not marked as a throwaway ('$THROWAWAY_CLUSTER_MARKER' on its postgres database).
Whoever created this server for throwing away marks it:  bin/mark-throwaway-cluster.sh   (a server with real data must never be marked)."
}
