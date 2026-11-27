#!/usr/bin/env bash
# Prints ROLES CLEAN (exit 0) when no portico_* role on the cluster has BYPASSRLS; otherwise lists them and exits 1.
# Run after a class R gate run: roles are cluster-wide, so a gate that forgot to put one back would poison every later run.
# Needs the standard PG* env vars.
set -u
bad="$(psql -X -At -d "${GATE_ADMIN_DB:-postgres}" -c "select string_agg(rolname, ' ' order by rolname) from pg_roles where rolname like 'portico\_%' and rolbypassrls")"
all="$(psql -X -At -d "${GATE_ADMIN_DB:-postgres}" -c "select string_agg(rolname || '=' || rolbypassrls::text, ' ' order by rolname) from pg_roles where rolname like 'portico\_%'")"
echo "roles: $all"
if [[ -z "$bad" ]]; then echo "ROLES CLEAN"; exit 0; fi
echo "ROLES STILL BYPASS RLS: $bad"; exit 1
