#!/usr/bin/env bash
# One-shot migration job (the `migrate` service). Runs the ordered migration chain as the postgres SUPERUSER, then gives each application login
# role its own password. Re-runnable: running it twice leaves the schema as it was (the migrations are idempotent; the proof compares a schema dump).
#
# env (all required unless marked):
#   PGHOST PGPORT(5432) PGUSER(postgres) PGPASSWORD PGDATABASE   the superuser connection to the database that will hold Portico
#   PORTICO_APP_PASSWORD      portico_app    (the request role)
#   PORTICO_AUTH_PASSWORD     portico_auth   (sign-in and claim; exists after migration 010)
#   PORTICO_SCANNER_PASSWORD  portico_scanner (the scan worker; exists after migration 011)
#   PORTICO_SEED_FILES        optional, colon-separated file names under /seed (the PROOF overlay only: the production compose file never sets it, and a pilot loads its tenants another way)
# A role that exists after the migrations needs its password variable; a variable without its role is reported and ignored (the migration that
# creates the role is not in this build). No two logins (the superuser included) may share a password, and none may be empty, shorter than 16 characters or the placeholder from .env.example.
set -euo pipefail
export PGPORT="${PGPORT:-5432}" PGUSER="${PGUSER:-postgres}"
: "${PGHOST:?PGHOST is required}" "${PGPASSWORD:?PGPASSWORD (the postgres superuser password) is required}" "${PGDATABASE:?PGDATABASE is required}"
fail() { echo "migrate: $*" >&2; exit 1; }
psql_() { psql -X -q -v ON_ERROR_STOP=1 "$@"; }

# ---- passwords: checked BEFORE the database is even contacted, so a weak or shared one is named as such and not as a failed login. The superuser's (PGPASSWORD) is held to the same rules as the roles': it is the most powerful login there is.
declare -A PW=( [postgres]="$PGPASSWORD" [portico_app]="${PORTICO_APP_PASSWORD:-}" [portico_auth]="${PORTICO_AUTH_PASSWORD:-}" [portico_scanner]="${PORTICO_SCANNER_PASSWORD:-}" )
declare -A WHO=( [postgres]="the postgres superuser (PGPASSWORD)" [portico_app]="portico_app" [portico_auth]="portico_auth" [portico_scanner]="portico_scanner" )
seen=""
for role in postgres portico_app portico_auth portico_scanner; do
  p="${PW[$role]}"
  [[ -z "$p" ]] && continue
  [[ "$p" != CHANGE_ME* ]] || fail "the password for ${WHO[$role]} is still the placeholder from .env.example"
  [[ ${#p} -ge 16 ]] || fail "the password for ${WHO[$role]} is shorter than 16 characters"
  case "$seen" in *"|$p|"*) fail "two logins share a password (${WHO[$role]} repeats an earlier one: the superuser, the request role and the sign-in role must each have their own)";; esac
  seen="$seen|$p|"
done
[[ -n "${PW[portico_app]}" ]] || fail "PORTICO_APP_PASSWORD is required"

echo "==> waiting for $PGHOST:$PGPORT"
for _ in $(seq 1 60); do pg_isready -q && break; sleep 1; done
pg_isready -q || fail "the database did not answer within 60 s"
[[ "$(psql_ -At -c 'select rolsuper from pg_roles where rolname = current_user' postgres)" == t ]] || fail "$PGUSER is not a superuser: migration 008 refuses to run as anything else (owner ruling 1)"

echo "==> database $PGDATABASE"
if [[ -z "$(psql_ -At -c "select 1 from pg_database where datname = '$PGDATABASE'" postgres)" ]]; then psql_ -c "create database \"$PGDATABASE\"" postgres; fi

echo "==> migrations (name order)"
n=0
for f in /migrations/*.sql; do
  echo "    $(basename "$f")"
  PGOPTIONS='-c client_min_messages=warning' psql_ -d "$PGDATABASE" -f "$f"
  n=$((n + 1))
done
[[ $n -gt 0 ]] || fail "no migrations in /migrations"

if [[ -n "${PORTICO_SEED_FILES:-}" ]]; then
  # The seeds insert fixed rows and are not re-runnable, so they load only into a database that has no tenant yet, and ALL of them in ONE transaction (psql -1): a seed
  # that fails half way leaves no tenant behind, so the next run sees an empty database and loads it again instead of skipping a half-seeded one.
  if [[ "$(psql_ -At -d "$PGDATABASE" -c 'select count(*) from tenant')" == 0 ]]; then
    echo "==> seed (one transaction)"
    IFS=: read -ra seeds <<< "$PORTICO_SEED_FILES"
    files=()
    for s in "${seeds[@]}"; do echo "    $s"; files+=(-f "/seed/$s"); done
    psql_ -1 -d "$PGDATABASE" "${files[@]}"
  else
    echo "==> seed skipped: the database already has tenants"
  fi
fi

echo "==> role passwords (environment provisioning, not schema: the migrations create the roles NOLOGIN)"
provisioned=""
for role in portico_app portico_auth portico_scanner; do
  exists="$(psql_ -At -d "$PGDATABASE" -c "select 1 from pg_roles where rolname = '$role'")"
  p="${PW[$role]}"
  if [[ -z "$exists" ]]; then
    [[ -z "$p" ]] || echo "    $role: no such role in this build; its password variable is ignored"
    continue
  fi
  [[ -n "$p" ]] || fail "$role exists after the migrations and its password variable is not set"
  # psql reads the password from the environment itself (\getenv) and uses it as a quoted literal (:'pw'): it is on neither argv nor stdin, so it is in no process list and no log.
  # (psql -v pw=... would put it on the command line, visible to every process in the container.)
  var="PORTICO_${role#portico_}_PASSWORD"; var="${var^^}"
  printf '\\getenv pw %s\nalter role %s login password :'"'"'pw'"'"';\n' "$var" "$role" | psql_ -d "$PGDATABASE"
  provisioned="$provisioned $role"
done
echo "    login enabled for:$provisioned"

# What the app's own start-up guard will insist on, said here first so the failure names the migration job and not the app.
bad="$(psql_ -At -d "$PGDATABASE" -c "select string_agg(rolname, ', ') from pg_roles where rolname like 'portico\_%' and (rolsuper or rolbypassrls)")"
[[ -z "$bad" ]] || fail "application role(s) with SUPERUSER or BYPASSRLS: $bad"
echo "migrate ok: $n migration files, schema md5 $(pg_dump -s -d "$PGDATABASE" | grep -Ev '^\\(un)?restrict ' | md5sum | cut -d' ' -f1)"   # pg_dump 16.10+ writes a random \restrict token
