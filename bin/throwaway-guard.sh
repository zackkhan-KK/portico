#!/usr/bin/env bash
# Sourced by every script that CREATES DATABASES or SETS ROLE PASSWORDS from PG* (bin/serve-app.sh, bin/mark-throwaway-cluster.sh, setup.sh, bin/status.sh, db/tests/mutation_gate.sh).
# It is the refusal that stops such a script from running on a server that is not a throwaway (the W4 incident: a test rig pointed at a database that held real data).
#
# THE CONTROL IS THE MARKER. The loopback check is a convenience, not a security boundary: a port-forward (ssh -L, a Docker published port, a Kubernetes port-forward) makes 127.0.0.1 a REMOTE
# server, and nothing on the client side can see that. What stops a script from touching a server that holds real data is that the cluster carries the marker, which the SANCTIONED way to set is
# bin/mark-throwaway-cluster.sh, which refuses to mark any cluster that is not fresh (a database besides postgres and the templates, a user object, schema or function, an extension other than
# plpgsql, a role other than the bootstrap superuser). It is a guard against MISTAKES, not against a person: anyone with superuser rights can run `comment on database postgres is '...'` by hand and
# defeat it, by design (a script cannot tell a throwaway from a server somebody has used if the person who runs it lies). Do not mark a server that is not a throwaway.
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
  # libpq treats a database name that contains `=` or starts with postgres:// or postgresql:// as a CONNECTION STRING, whose host overrides PGHOST: a PGDATABASE or a -d value like that can send a
  # psql call to another server after every check above has passed. PGDATABASE is refused here whatever the script does with it; GATE_ADMIN_DB is the mutation gate's maintenance database.
  local v
  for v in PGDATABASE GATE_ADMIN_DB; do
    case "${!v:-}" in
      *=*|postgres://*|postgresql://*) throwaway_refuse "$v is a connection string (it contains '=' or starts with postgres:// or postgresql://): libpq would take its host from it, not from PGHOST." ;;
    esac
  done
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

# Freshness is checked when a cluster is MARKED, and again by the scripts that drop databases: a marked cluster can have gained a database since. The databases a rig of this repository makes
# are named portico, portico_*, mg_<epoch>_<pid>[_*] (the mutation gate) and guard_* (the proofs); anything else is unexpected.
#   portico, portico_*                 setup.sh, bin/serve-app.sh, bin/status.sh, the rollback checks
#   mg_<10-digit epoch>_<pid>_<name>   the mutation gate (template, clones and mutants: ${PREFIX}_tpl, ${PREFIX}_<tag>_<name>, ${PREFIX}_m<n>)
#   guard_<name>_<digits>              the guard proofs (artifacts/w6/serve-guard/scripts/guard-proof.sh)
# A NAME is not enough to be dropped: every database these scripts create carries a database COMMENT (THROWAWAY_DB_COMMENT, or the provisioner's 'portico:e2e-throwaway'), and
# throwaway_drop_database refuses an existing database without one. So a developer's own `portico` database on a marked cluster is never dropped by setup.sh: say so, comment it or drop
# it yourself.
THROWAWAY_EXPECTED_DB_RE='^(portico|portico_[a-z0-9_]*|mg_[0-9]{10}_[0-9]+_[a-z0-9_]+|guard_[a-z0-9_]+_[0-9]+)$'
THROWAWAY_DB_COMMENT='portico:rig-database'
THROWAWAY_E2E_COMMENT='portico:e2e-throwaway'
throwaway_unexpected_databases() {
  psql -X -At -d postgres -c "select coalesce(string_agg(datname, ', ' order by datname), '') from pg_database where datname not in ('postgres', 'template0', 'template1') and datname !~ '$THROWAWAY_EXPECTED_DB_RE'" 2>&1
}
# The drop-capable scripts (setup.sh, db/tests/mutation_gate.sh, bin/status.sh) REFUSE a marked cluster that holds a database this rig did not make.
throwaway_refuse_if_unexpected_databases() {
  local extra; extra="$(throwaway_unexpected_databases)" || throwaway_refuse "cannot list the databases of the cluster (${extra%%$'\n'*})."
  [[ -z "$extra" ]] || throwaway_refuse "the cluster at ${PGHOST:-?}:${PGPORT:-5432} is marked as a throwaway but holds a database this rig did not make ($extra): a script that drops databases will not run beside it."
}
# The comment of a database, or nothing when it does not exist (no row) or has none.
throwaway_db_comment() {
  psql -X -At -d postgres -c "select coalesce(shobj_description(oid, 'pg_database'), '') from pg_database where datname = '$1'" 2>&1
}
# Create a database and say, on the database itself, that a script of this rig made it and may drop it.
throwaway_create_database() {
  throwaway_refuse_unless_db_name "$1"
  PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "create database \"$1\"" -c "comment on database \"$1\" is '$THROWAWAY_DB_COMMENT'"
}
# The comment check alone, for a database a script will WRITE TO but did not create (the rollback checks): refuses unless it carries the rig's comment.
throwaway_refuse_unless_rig_database() {
  local c; c="$(throwaway_db_comment "$1")" || throwaway_refuse "cannot read database $1 (${c%%$'\n'*})."
  [[ "$c" == "$THROWAWAY_DB_COMMENT" || "$c" == "$THROWAWAY_E2E_COMMENT" ]] \
    || throwaway_refuse "database '$1' is not marked as made by this rig (comment '$THROWAWAY_DB_COMMENT'): this script writes to it. setup.sh and bin/serve-app.sh create such databases; mark one by hand only if you made it for this."
}
# Drop a database, immediately after (1) a fresh look at the cluster for databases this rig did not make and (2) a look at the database's own comment: one that exists WITHOUT the rig's
# comment is somebody's, and is never dropped by a script of this repository. A database that does not exist is nothing to drop.
throwaway_drop_database() {
  throwaway_refuse_unless_db_name "$1"
  throwaway_refuse_if_unexpected_databases
  local c; c="$(psql -X -At -d postgres -c "select coalesce(shobj_description(oid, 'pg_database'), '') from pg_database where datname = '$1'" 2>&1)" || throwaway_refuse "cannot read database $1 (${c%%$'\n'*})."
  if psql -X -At -d postgres -c "select 1 from pg_database where datname = '$1'" 2>/dev/null | grep -q 1; then
    [[ "$c" == "$THROWAWAY_DB_COMMENT" || "$c" == "$THROWAWAY_E2E_COMMENT" ]] \
      || throwaway_refuse "database '$1' exists and is not marked as made by this rig (comment '$THROWAWAY_DB_COMMENT'), so this script will not drop it. If it is disposable, drop it yourself or comment it:  psql -d postgres -c \"comment on database \\\"$1\\\" is '$THROWAWAY_DB_COMMENT'\""
  fi
  PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "drop database if exists \"$1\""
}
# bin/serve-app.sh only creates and alters, so it WARNS instead.
throwaway_warn_if_unexpected_databases() {
  local extra; extra="$(throwaway_unexpected_databases)" || return 0
  [[ -z "$extra" ]] || echo "WARNING: the throwaway cluster at ${PGHOST:-?}:${PGPORT:-5432} holds a database this rig did not make ($extra). Is this really a throwaway server?" >&2
}
# Why a cluster is NOT fresh, or nothing. Used by bin/mark-throwaway-cluster.sh: a server that has been used for anything is not marked. Counts what a used server has and a new one has not:
# databases besides postgres and the templates, user objects, user schemas, user functions, extensions other than plpgsql, and roles other than the bootstrap superuser and the pg_* roles.
throwaway_freshness_problem() {
  local q r
  q() { psql -X -At -d postgres -c "$1" 2>&1; }
  r="$(q "select string_agg(datname, ', ' order by datname) from pg_database where datname not in ('postgres', 'template0', 'template1')")" || { echo "cannot read the cluster (${r%%$'\n'*})"; return; }
  [[ -z "$r" ]] || { echo "it has databases besides postgres and the templates ($r)"; return; }
  r="$(q "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind in ('r', 'p', 'v', 'm', 'S', 'f') and n.nspname not in ('pg_catalog', 'information_schema', 'pg_toast')")"
  [[ "$r" == 0 ]] || { echo "its postgres database has $r user object(s)"; return; }
  r="$(q "select string_agg(nspname, ', ' order by nspname) from pg_namespace where nspname not in ('public', 'information_schema') and nspname !~ '^pg_'")"
  [[ -z "$r" ]] || { echo "its postgres database has user schemas ($r)"; return; }
  r="$(q "select string_agg(extname, ', ' order by extname) from pg_extension where extname <> 'plpgsql'")"
  [[ -z "$r" ]] || { echo "its postgres database has extensions besides plpgsql ($r)"; return; }     # before the functions: an extension brings its own
  r="$(q "select count(*) from pg_event_trigger")"
  [[ "$r" == 0 ]] || { echo "its postgres database has $r event trigger(s)"; return; }                  # before the functions: an event trigger needs one
  r="$(q "select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname not in ('pg_catalog', 'information_schema')")"
  [[ "$r" == 0 ]] || { echo "its postgres database has $r user function(s)"; return; }
  r="$(q "select string_agg(rolname, ', ' order by rolname) from pg_roles where oid <> 10 and rolname !~ '^pg_'")"
  [[ -z "$r" ]] || { echo "the cluster has roles besides its bootstrap superuser ($r)"; return; }
  # What a used server has beyond those: user types (enum, domain, range, composite), event triggers, and anything in template1 (every new database would inherit it).
  r="$(q "select count(*) from pg_type t join pg_namespace n on n.oid = t.typnamespace where n.nspname not in ('pg_catalog', 'information_schema', 'pg_toast') and (t.typtype in ('e', 'd', 'r', 'm') or (t.typtype = 'c' and t.typrelid in (select oid from pg_class where relkind = 'c')))")"
  [[ "$r" == 0 ]] || { echo "its postgres database has $r user type(s)"; return; }
  r="$(psql -X -At -d template1 -c "select (select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind in ('r', 'p', 'v', 'm', 'S', 'f', 'c') and n.nspname not in ('pg_catalog', 'information_schema', 'pg_toast')) + (select count(*) from pg_namespace where nspname not in ('public', 'information_schema') and nspname !~ '^pg_') + (select count(*) from pg_extension where extname <> 'plpgsql') + (select count(*) from pg_proc p join pg_namespace n on n.oid = p.pronamespace where n.nspname not in ('pg_catalog', 'information_schema'))" 2>&1)" || { echo "cannot read template1 (${r%%$'\n'*})"; return; }
  [[ "$r" == 0 ]] || { echo "template1 holds $r user object(s) (schemas, tables, functions or extensions): every new database would inherit them"; return; }
}

# For scripts that should SKIP a part rather than stop (bin/status.sh): 0 when both parts pass, 1 otherwise, nothing printed, nothing exited.
throwaway_ok() { ( throwaway_refuse_unless_loopback && throwaway_refuse_unless_marked && throwaway_refuse_if_unexpected_databases ) > /dev/null 2>&1; }
# The reason throwaway_ok said no, in one line (the first line of the refusal, without its "Refusing: "); nothing when it passes. For status.sh's SKIPPED line.
throwaway_reason() {
  local r; r="$( ( throwaway_refuse_unless_loopback && throwaway_refuse_unless_marked && throwaway_refuse_if_unexpected_databases ) 2>&1 >/dev/null )" || true
  r="${r%%$'\n'*}"; echo "${r#Refusing: }"
}

# A database name that is safe to put in SQL unquoted and in a command line.
throwaway_refuse_unless_db_name() {
  [[ "$1" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] || throwaway_refuse "the database name '$1' is not ^[a-z_][a-z0-9_]{0,62}\$."
}
