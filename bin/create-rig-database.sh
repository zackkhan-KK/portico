#!/usr/bin/env bash
# Creates ONE database that carries the rig's comment, on the throwaway cluster PG* points at. This is what CI (and anything else that makes a database for the rig's scripts to write to or drop) uses
# instead of a raw `create database`: the scripts that write to or drop a database (db/tests/rollback_00*_check.sh, setup.sh, bin/throwaway-guard.sh) refuse one that does not carry the comment,
# and a name-matching database without it counts as a database the rig did not make (bin/throwaway-guard.sh, throwaway_unexpected_databases).
#   bin/create-rig-database.sh <database name>
# It refuses a server that is not this machine and one that is not marked as a throwaway cluster, and a name that is not ^[a-z_][a-z0-9_]{0,62}$. Exit 0 created; 2 refused; 64 usage.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
[[ $# -eq 1 ]] || { sed -n '5p' "$0" >&2; exit 64; }
. bin/throwaway-guard.sh
throwaway_refuse_unless_loopback
throwaway_refuse_unless_marked
throwaway_create_database "$1"
echo "created database $1 (comment '$THROWAWAY_DB_COMMENT')"
