#!/usr/bin/env bash
# Restore a backup made by deploy/backup.sh into a FRESH Portico stack, then verify it against the backup's manifest.
#   deploy/restore.sh <backup dir>
# env: PORTICO_ENV_FILE, PORTICO_PROJECT, PORTICO_COMPOSE_EXTRA (as in backup.sh)
# "Fresh" means: the stack's volumes are new (docker compose down -v, or a new project name) and deploy/.env holds the same POSTGRES_DB and the same data-protection setup.
# This script never drops anything: it refuses a database that already has tables. Order: db up -> roles -> database -> volumes -> migrate (idempotent: sets the role passwords from
# deploy/.env) -> app up -> verify (row counts, schema md5, attachment checksums). Exit 0 only when the verification passes.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
bk="${1:?usage: deploy/restore.sh <backup dir>}"
ENVF="${PORTICO_ENV_FILE:-$HERE/.env}"
[[ -f "$ENVF" ]] || { echo "restore: $ENVF not found (PORTICO_ENV_FILE)" >&2; exit 64; }
envval() { sed -n "s/^$1=//p" "$ENVF" | head -1; }
PROJECT="${PORTICO_PROJECT:-$(envval COMPOSE_PROJECT_NAME)}"; PROJECT="${PROJECT:-portico}"
DB="$(envval POSTGRES_DB)"
# shellcheck disable=SC2206
dc() { docker compose -p "$PROJECT" -f "$HERE/compose.yaml" ${PORTICO_COMPOSE_EXTRA:-} --env-file "$ENVF" "$@"; }
psql_() { dc exec -T db psql -X -At -U postgres "$@"; }
bk="$(cd "$bk" && pwd)"
for f in db.dump globals.sql attachments.tgz keys.tgz outbox.tgz manifest.txt SHA256SUMS; do [[ -f "$bk/$f" ]] || { echo "restore: $bk/$f is missing" >&2; exit 64; }; done

echo "==> checksums"
( cd "$bk" && shasum -a 256 -c SHA256SUMS ) || { echo "restore: the backup does not match its checksums; nothing was changed" >&2; exit 1; }

echo "==> database service"
dc up -d --wait db
[[ -z "$(psql_ -c "select 1 from pg_database where datname = '$DB'")" ]] \
  || [[ "$(psql_ -d "$DB" -c "select count(*) from information_schema.tables where table_schema = 'public'")" == 0 ]] \
  || { echo "restore: database $DB already has tables. Restore into a fresh stack (docker compose down -v, or another project name); this script never drops a database." >&2; exit 1; }

echo "==> roles (attributes only; passwords come from deploy/.env in the migrate step)"
# The bootstrap role postgres already exists; every other role must not.
dc exec -T db psql -X -q -U postgres -v ON_ERROR_STOP=0 -f - < "$bk/globals.sql" 2>&1 | grep -Ev 'already exists|^$' || true

echo "==> database"
[[ -n "$(psql_ -c "select 1 from pg_database where datname = '$DB'")" ]] || psql_ -c "create database \"$DB\" template template0" > /dev/null
dc exec -T db pg_restore -U postgres -d "$DB" --exit-on-error < "$bk/db.dump"

echo "==> volumes"
dc up --no-start app > /dev/null 2>&1 || true      # creates the volumes with the labels Compose expects, starts nothing
for v in attachments keys outbox; do
  docker run --rm -v "${PROJECT}_${v}:/data" -v "$bk:/backup:ro" --entrypoint sh postgres:16 -c "find /data -mindepth 1 -delete && tar -xzf /backup/$v.tgz -C /data --numeric-owner -p"
done

echo "==> migrate (idempotent) and app"
dc up -d --wait

echo "==> verify against the manifest"
fail=0
want_md5="$(sed -n 's/^schema md5: //p' "$bk/manifest.txt")"
got_md5="$(dc exec -T db pg_dump -s -U postgres -d "$DB" | grep -Ev '^\\(un)?restrict ' | md5sum | cut -d' ' -f1)"
if [[ "$want_md5" == "$got_md5" ]]; then echo "schema md5 $got_md5: same"; else echo "schema md5 DIFFERS: backup $want_md5, restored $got_md5"; fail=1; fi
sed -n '/^## row counts/,/^## attachments/p' "$bk/manifest.txt" | sed '1d;$d' | sort > /tmp/.restore-want.$$
q="$(psql_ -d "$DB" -c "select string_agg(format('select %L as t, count(*) as n from public.%I', c.relname, c.relname), ' union all ' order by c.relname) from pg_class c where c.relnamespace = 'public'::regnamespace and c.relkind = 'r'")"
psql_ -d "$DB" -c "select t || ' ' || n from ($q) x order by t" | sort > /tmp/.restore-got.$$
if diff -q /tmp/.restore-want.$$ /tmp/.restore-got.$$ > /dev/null; then echo "row counts: $(wc -l < /tmp/.restore-got.$$ | tr -d ' ') tables, all equal"; else echo "row counts DIFFER:"; diff /tmp/.restore-want.$$ /tmp/.restore-got.$$ || true; fail=1; fi
rm -f /tmp/.restore-want.$$ /tmp/.restore-got.$$
sed -n '/^## attachments/,$p' "$bk/manifest.txt" | sed '1d' | sort > /tmp/.restore-awant.$$
docker run --rm -v "${PROJECT}_attachments:/data:ro" --entrypoint sh postgres:16 -c 'cd /data && find . -type f | sort | while read -r f; do sha256sum "$f"; done' | sort > /tmp/.restore-agot.$$
if diff -q /tmp/.restore-awant.$$ /tmp/.restore-agot.$$ > /dev/null; then echo "attachments: $(wc -l < /tmp/.restore-agot.$$ | tr -d ' ') files, every checksum equal"; else echo "attachments DIFFER:"; diff /tmp/.restore-awant.$$ /tmp/.restore-agot.$$ || true; fail=1; fi
rm -f /tmp/.restore-awant.$$ /tmp/.restore-agot.$$
st="$(docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-app-1" 2>/dev/null || echo unknown)"
echo "app container health: $st"; [[ "$st" == healthy ]] || fail=1
if [[ $fail -eq 0 ]]; then echo "RESTORE VERIFIED"; else echo "RESTORE FAILED VERIFICATION"; exit 1; fi
