#!/usr/bin/env bash
# Backup of a running Portico stack: the database (pg_dump, custom format), the role definitions (no passwords), and the three volumes
# (attachments, data-protection keys, outbox) as tar files that keep owner and mode. Run it from anywhere on the VM:
#   deploy/backup.sh <backup dir>         (the directory must not exist yet; it is created mode 700, its files mode 600)
# env: PORTICO_ENV_FILE (default deploy/.env), PORTICO_PROJECT (default COMPOSE_PROJECT_NAME from the env file, else portico),
#      PORTICO_COMPOSE_EXTRA (extra `-f file` arguments, used only by the local proofs)
# What the directory holds:
#   db.dump           pg_dump -Fc of the application database          globals.sql   roles and their attributes, NO password hashes
#   attachments.tgz   keys.tgz   outbox.tgz                            manifest.txt  row count of every public table, schema md5, file checksums
#   SHA256SUMS        checksums of all of the above (restore.sh checks them first)
# The backup contains personal data, submitted documents and the data-protection keys: keep it as private as the database, off the VM, and test a restore (deploy/README.md).
# A running stack is backed up without stopping it: pg_dump is a consistent snapshot; the volumes are copied just after, so a file stored in between is in the volume and not in the
# dump (it is an orphan: harmless) and never the other way round.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${1:?usage: deploy/backup.sh <backup dir>}"
ENVF="${PORTICO_ENV_FILE:-$HERE/.env}"
[[ -f "$ENVF" ]] || { echo "backup: $ENVF not found (PORTICO_ENV_FILE)" >&2; exit 64; }
envval() { sed -n "s/^$1=//p" "$ENVF" | head -1; }
PROJECT="${PORTICO_PROJECT:-$(envval COMPOSE_PROJECT_NAME)}"; PROJECT="${PROJECT:-portico}"
DB="$(envval POSTGRES_DB)"; [[ -n "$DB" ]] || { echo "backup: POSTGRES_DB is not set in $ENVF" >&2; exit 64; }
# shellcheck disable=SC2206
dc() { docker compose -p "$PROJECT" -f "$HERE/compose.yaml" ${PORTICO_COMPOSE_EXTRA:-} --env-file "$ENVF" "$@"; }
[[ ! -e "$out" ]] || { echo "backup: $out exists; a backup never overwrites another" >&2; exit 64; }
umask 077
mkdir -p "$out"
out="$(cd "$out" && pwd)"
dc exec -T db true 2>/dev/null || { echo "backup: the db service of project $PROJECT is not running" >&2; exit 1; }
psql_() { dc exec -T db psql -X -At -U postgres -d "$DB" "$@"; }

echo "==> database"
dc exec -T db pg_dump -U postgres -Fc "$DB" > "$out/db.dump"
dc exec -T db pg_dumpall -U postgres --globals-only --no-role-passwords > "$out/globals.sql"

echo "==> volumes"
for v in attachments keys outbox; do
  # tar as root inside a throwaway container keeps numeric owner and mode (uid 10001, mode 700)
  docker run --rm -v "${PROJECT}_${v}:/data:ro" -v "$out:/backup" --entrypoint tar postgres:16 -czf "/backup/$v.tgz" --numeric-owner -C /data .
done

echo "==> manifest"
{
  echo "portico backup"
  echo "taken (UTC): $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "project: $PROJECT; database: $DB; postgres: $(psql_ -c 'show server_version')"
  echo "schema md5: $(dc exec -T db pg_dump -s -U postgres -d "$DB" | grep -Ev '^\\(un)?restrict ' | md5sum | cut -d' ' -f1)"
  echo "migrations in this build's chain are not recorded: the schema md5 above is what a restore must reproduce"
  echo "## row counts (public tables, exact)"
  psql_ -c "select string_agg(format('select %L as t, count(*) as n from public.%I', c.relname, c.relname), ' union all ' order by c.relname) from pg_class c where c.relnamespace = 'public'::regnamespace and c.relkind = 'r'" \
    | { read -r q; psql_ -c "select t || ' ' || n from ($q) x order by t"; }
  echo "## attachments (sha256 of every file under /data/attachments)"
  docker run --rm -v "${PROJECT}_attachments:/data:ro" --entrypoint sh postgres:16 -c 'cd /data && find . -type f | sort | while read -r f; do sha256sum "$f"; done'
} > "$out/manifest.txt"
( cd "$out" && shasum -a 256 db.dump globals.sql attachments.tgz keys.tgz outbox.tgz manifest.txt > SHA256SUMS )
chmod 600 "$out"/*
echo "backup written to $out"
ls -l "$out" | sed -n '2,$p'
