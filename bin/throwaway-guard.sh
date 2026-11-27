#!/usr/bin/env bash
# Sourced by every script that CREATES DATABASES or SETS ROLE PASSWORDS from PG* (bin/serve-app.sh, bin/mark-throwaway-cluster.sh, setup.sh, bin/status.sh, db/tests/mutation_gate.sh).
# It is the refusal that stops such a script from running on a server that is not a throwaway (the W4 incident: a test rig pointed at a database that held real data).
#
# THE CONTROL IS THE MARKER. The loopback check is a convenience, not a security boundary: a port-forward (ssh -L, a Docker published port, a Kubernetes port-forward) makes 127.0.0.1 a REMOTE
# server, and nothing on the client side can see that. What stops a script from touching a server that holds real data is that the cluster carries the marker, which is set only by
# bin/mark-throwaway-cluster.sh, which refuses to mark any cluster that is not fresh (any database besides postgres and the templates, or any user table in postgres).
#
#   1. throwaway_refuse_unless_loopback   the connection is to THIS machine as far as the environment says: PGHOST is SET and is a loopback address, localhost or ONE unix socket directory (/...),
#                                         with no comma in PGHOST or PGHOSTADDR (a host list "/nonexistent,db.example.com" makes libpq try the socket and then connect to the remote host over TCP),
#                                         no PGHOSTADDR that is not loopback, no PGSERVICE or PGSERVICEFILE (a service file names any host). PGHOST must be set so that psql and the app cannot reach different
#                                         clusters through a socket default and a TCP default. This part makes no connection and runs no SQL.
#   2. throwaway_refuse_unless_marked     the CLUSTER carries the marker: the comment 'portico:e2e-throwaway-cluster' on its `postgres` database, read with one SELECT. If it cannot be
#                                         read, or is not exactly that, the script stops before the first `create database`, `drop database` or `alter role`.
#
# No environment variable, flag or argument overrides either part.
THROWAWAY_CLUSTER_MARKER='portico:e2e-throwaway-cluster'

throwaway_refuse() { echo "Refusing: $*" >&2; exit 2; }

# A comma first: it is the arm that matters most (a list is the way past the others).
throwaway_is_loopback() {
  case "$1" in
    *,*) return 1 ;;
    /?*|127.0.0.1|localhost|::1) return 0 ;;
    *) return 1 ;;
  esac
}

throwaway_refuse_unless_loopback() {
  case "${PGHOST:-}${PGHOSTADDR:-}" in *,*) throwaway_refuse "PGHOST or PGHOSTADDR contains a comma (a host list): libpq tries each host in turn, so a list can end at a remote server whatever its first entry is." ;; esac
  [[ -n "${PGHOST:-}" ]] || throwaway_refuse "PGHOST is not set: set it to 127.0.0.1 (or a socket directory) so psql and the app reach the same cluster."
  throwaway_is_loopback "$PGHOST" || throwaway_refuse "PGHOST '${PGHOST}' is not this machine (127.0.0.1, ::1, localhost or one unix socket directory only). This script creates databases and sets role passwords."
  if [[ -n "${PGHOSTADDR:-}" ]]; then
    throwaway_is_loopback "$PGHOSTADDR" || throwaway_refuse "PGHOSTADDR '$PGHOSTADDR' is not this machine: libpq connects to it whatever PGHOST says."
  fi
  [[ -z "${PGSERVICE:-}" && -z "${PGSERVICEFILE:-}" ]] || throwaway_refuse "PGSERVICE / PGSERVICEFILE are set: a service file can name any host, so this script does not use one."
}

# The marker, or the reason it cannot be read. Prints the marker (possibly empty) on success.
throwaway_read_marker() {
  psql -X -At -d postgres -c "select coalesce(shobj_description(oid, 'pg_database'), '') from pg_database where datname = 'postgres'" 2>&1
}

throwaway_refuse_unless_marked() {
  local got
  got="$(throwaway_read_marker)" || throwaway_refuse "cannot read the marker on the cluster at ${PGHOST:-?}:${PGPORT:-5432} (${got%%$'\n'*})."
  [[ "$got" == "$THROWAWAY_CLUSTER_MARKER" ]] || throwaway_refuse "the cluster at ${PGHOST:-?}:${PGPORT:-5432} is not marked as a throwaway ('$THROWAWAY_CLUSTER_MARKER' on its postgres database).
Whoever created this server for throwing away marks it:  bin/mark-throwaway-cluster.sh   (it refuses a cluster that is not fresh; a server with real data must never be marked)."
}

# For scripts that should SKIP a part rather than stop (bin/status.sh): 0 when both parts pass, 1 otherwise, nothing printed, nothing exited.
throwaway_ok() { ( throwaway_refuse_unless_loopback && throwaway_refuse_unless_marked ) > /dev/null 2>&1; }

# A database name that is safe to put in SQL unquoted and in a command line.
throwaway_refuse_unless_db_name() {
  [[ "$1" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] || throwaway_refuse "the database name '$1' is not ^[a-z_][a-z0-9_]{0,62}\$."
}
