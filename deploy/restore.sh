#!/usr/bin/env bash
# Restore a backup made by deploy/backup.sh into a FRESH Portico stack, then verify it against the backup's manifest.
#   deploy/restore.sh [--force-volumes] <backup dir>
# env: PORTICO_BACKUP_IDENTITY   (required) the age identity (private key) file that opens data.tar.age        } held OFF the VM; bring them here for the restore and take them away
#      PORTICO_KEYRING_IDENTITY  (required) the age identity file that opens keyring.tar.age                 } after it, by two different people or devices
#      PORTICO_ENV_FILE, PORTICO_PROJECT, PORTICO_COMPOSE_EXTRA (as in backup.sh), PORTICO_HELPER_IMAGE
# "Fresh" means: the stack's volumes are new (docker compose down -v, or a new project name) and deploy/.env holds the same POSTGRES_DB and the same data-protection setup.
# This script never drops anything. It REFUSES, before it changes anything: a backup that does not decrypt or does not match its checksums; a database that already has tables; and a target
# volume (attachments, keys, outbox) that is not empty, unless --force-volumes says to empty it (the volumes only: never the database).
# Order: decrypt -> checksums -> db up -> volumes empty? -> roles -> pg_restore -> VERIFY (schema md5 and row counts, BEFORE the migration job runs: a restore that is wrong must not be
# hidden by a migration that repairs it) -> volumes -> migrate (idempotent: sets the role passwords from deploy/.env) -> app up -> verify again (md5, counts, attachment checksums, health).
# Exit 0 only when every verification passes; "DIFFER" names what did not.
set -euo pipefail
export LC_ALL=C      # sort and join must agree on one collation
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
force_volumes=0; expect="${PORTICO_EXPECT_SHA256:-}"
while [[ "${1:-}" == --* ]]; do
  case "$1" in
    --force-volumes) force_volumes=1; shift ;;
    --expect-sha256) expect="${2:?--expect-sha256 needs the record file}"; shift 2 ;;
    *) echo "restore: unknown option $1" >&2; exit 64 ;;
  esac
done
bk="${1:?usage: deploy/restore.sh [--force-volumes] --expect-sha256 <record file> <backup dir>}"
# THE PINNED RECORD (deploy-1.3 item 1). age says a file was not changed AFTER it was made; it does not say who made it, and the recipient (public) key that makes a valid archive is on the VM.
# A forger who can write the backup store can therefore make a SELF-CONSISTENT archive: altered payload, regenerated SHA256SUMS, encrypted to the recipient. So restore refuses to go on unless the
# operator supplies the sha256 of data.tar.age and keyring.tar.age FROM THEIR OWN RECORD (the lines backup.sh printed when the backup was taken, kept off the VM and off the backup store). We pin
# hashes rather than sign because signing needs a second tool and a second key pair on the operator's side and a signing key that must never be on the VM, while a hash line the operator
# already copied is something they hold anyway; the cost is that the record must be kept per backup. There is no override and no "skip".
[[ -n "$expect" && -f "$expect" ]] || { echo "restore: --expect-sha256 <file> (or PORTICO_EXPECT_SHA256) is required: the sha256 lines of data.tar.age and keyring.tar.age from YOUR record of the backup (what backup.sh printed). Nothing was changed." >&2; exit 64; }
ENVF="${PORTICO_ENV_FILE:-$HERE/.env}"
[[ -f "$ENVF" ]] || { echo "restore: $ENVF not found (PORTICO_ENV_FILE)" >&2; exit 64; }
envval() { sed -n "s/^$1=//p" "$ENVF" | head -1; }
PROJECT="${PORTICO_PROJECT:-$(envval COMPOSE_PROJECT_NAME)}"; PROJECT="${PROJECT:-portico}"
DB="$(envval POSTGRES_DB)"
HELPER="${PORTICO_HELPER_IMAGE:-postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5}"
# shellcheck disable=SC2206
dc() { docker compose -p "$PROJECT" -f "$HERE/compose.yaml" ${PORTICO_COMPOSE_EXTRA:-} --env-file "$ENVF" "$@"; }
psql_() { dc exec -T db psql -X -At -U postgres "$@"; }
sha256() { if command -v sha256sum > /dev/null; then sha256sum "$@"; else shasum -a 256 "$@"; fi; }
command -v age > /dev/null || { echo "restore: age is not installed (apt install age)" >&2; exit 64; }
[[ -s "${PORTICO_BACKUP_IDENTITY:-}" && -s "${PORTICO_KEYRING_IDENTITY:-}" ]] || { echo "restore: PORTICO_BACKUP_IDENTITY and PORTICO_KEYRING_IDENTITY must name the two age identity files" >&2; exit 64; }
bk="$(cd "$bk" && pwd)"
for f in data.tar.age keyring.tar.age; do [[ -f "$bk/$f" ]] || { echo "restore: $bk/$f is missing" >&2; exit 64; }; done
echo "==> the operator's record (before anything is decrypted)"
for f in data.tar.age keyring.tar.age; do
  want="$(awk -v f="$f" '$2 == f {print $1}' "$expect" | head -1)"
  [[ "$want" =~ ^[0-9a-f]{64}$ ]] || { echo "restore: $expect holds no sha256 line for $f. Nothing was changed." >&2; exit 64; }
  got="$(sha256 "$bk/$f" | cut -d' ' -f1)"
  if [[ "$got" == "$want" ]]; then echo "$f: sha256 equals the operator's record"; else echo "restore: $f does NOT match the operator's record (record $want, file $got): the archive is not the one that was taken (altered, replaced or forged). Nothing was changed." >&2; exit 1; fi
done
umask 077
stage="$(mktemp -d "${PORTICO_BACKUP_STAGING:-${TMPDIR:-/tmp}}/portico-restore.XXXXXX")"
trap 'rm -rf "$stage"' EXIT

echo "==> decrypt"
# A wrong key and a changed byte both end here: age authenticates every chunk of the file. The members are listed and checked BEFORE anything is extracted.
want_members="SHA256SUMS attachments.tgz db.dump globals.sql manifest.txt outbox.tgz"   # in C-locale sort order (LC_ALL=C above)
{ age -d -i "$PORTICO_BACKUP_IDENTITY" < "$bk/data.tar.age" > "$stage/data.tar"; } 2> "$stage/age.err" || { echo "restore: data.tar.age did not decrypt ($(head -1 "$stage/age.err")); nothing was changed" >&2; exit 1; }
got_members="$(tar -tf "$stage/data.tar" | sort | tr '\n' ' ' | sed 's/ $//')"
[[ "$got_members" == "$want_members" ]] || { echo "restore: data.tar.age holds unexpected members ($got_members); nothing was changed" >&2; exit 1; }
tar -xf "$stage/data.tar" -C "$stage" --no-same-owner --no-same-permissions && rm -f "$stage/data.tar"
{ age -d -i "$PORTICO_KEYRING_IDENTITY" < "$bk/keyring.tar.age" > "$stage/keyring.tar"; } 2> "$stage/age.err" || { echo "restore: keyring.tar.age did not decrypt ($(head -1 "$stage/age.err")); nothing was changed" >&2; exit 1; }
[[ "$(tar -tf "$stage/keyring.tar")" == keys.tgz ]] || { echo "restore: keyring.tar.age holds unexpected members; nothing was changed" >&2; exit 1; }
tar -xf "$stage/keyring.tar" -C "$stage" --no-same-owner --no-same-permissions && rm -f "$stage/keyring.tar"

echo "==> checksums (SHA256SUMS was inside the encryption)"
( cd "$stage" && sha256 -c SHA256SUMS ) || { echo "restore: the backup does not match its checksums; nothing was changed" >&2; exit 1; }

echo "==> members (every one a regular file; no symlink or special file anywhere in the archives) and globals.sql (an allow-list)"
# tar -tvf prints the type in its first column: anything but a regular file ('-') is refused, and attachments.tgz may not contain a link (a link out of the volume).
for t in attachments.tgz keys.tgz outbox.tgz; do
  bad="$({ tar -tvzf "$stage/$t" | awk '{print substr($1, 1, 1)}' | grep -vE '^[-d]$' || true; } | sort -u | tr -d '\n')"   # grep -v finding nothing (every member fine) exits 1: that must not end the script
  [[ -z "$bad" ]] || { echo "restore: $t holds a member that is not a regular file or directory (type '$bad'): refused. Nothing was changed." >&2; exit 1; }
done
# globals.sql is generated by pg_dumpall --globals-only --no-role-passwords and runs as superuser, so every line must be one of the few things that output contains: comments and blanks,
# SET lines, set_config, CREATE ROLE <name>;, ALTER ROLE <name> WITH <attributes>;, ALTER ROLE <name> SET <setting>;, GRANT <role> TO <role> ... ;, and pg_dump's \restrict / \unrestrict guards.
# Anything else (a psql metacommand such as \! or \c, any other statement) is refused, whole.
# The patterns are in deploy/restore-globals.allow, one ERE per line, each anchored.
offending="$({ grep -vEf "$HERE/restore-globals.allow" "$stage/globals.sql" || true; } | head -3)"   # nothing outside the list is exit 1 from grep: not an error
[[ -z "$offending" ]] || { echo "restore: globals.sql holds a line outside the allow-list (first: $(printf '%s' "$offending" | head -1 | cut -c1-120)): refused whole. Nothing was changed." >&2; exit 1; }

echo "==> attachments: every file in attachments.tgz against the manifest, BEFORE any volume is written"
# The manifest lists the sha256 of EVERY file in the archive, a zero-byte file and the exports-root marker (exports/.portico-exports-root, W5.4) included: nothing is skipped. The archive is unpacked
# into the stage directory (no owner, no mode taken from it) and hashed there, and the two lists must be identical. A changed byte, a changed or MISSING marker, an extra file all say DIFFER and stop here.
mkdir "$stage/att" && tar -xzf "$stage/attachments.tgz" -C "$stage/att" --no-same-owner --no-same-permissions
( cd "$stage/att" && find . -type f | sort | while read -r f; do sha256 "$f"; done ) | sort > "$stage/att.arch"
sed -n '/^## attachments/,$p' "$stage/manifest.txt" | sed '1d' | sort > "$stage/att.manifest"
if diff -q "$stage/att.manifest" "$stage/att.arch" > /dev/null; then echo "attachments in the archive: $(wc -l < "$stage/att.arch" | tr -d ' ') files (zero-byte ones and the exports-root marker included), every sha256 equal to the manifest"
else echo "attachments DIFFER between the manifest and the archive (manifest < | > archive):"; diff "$stage/att.manifest" "$stage/att.arch" | grep '^[<>]' | cut -c1-140 | head -6; echo "RESTORE FAILED VERIFICATION: attachments.tgz does not match the manifest; nothing was changed" >&2; exit 1; fi

echo "==> database service"
dc up -d --wait db
[[ -z "$(psql_ -c "select 1 from pg_database where datname = '$DB'")" ]] \
  || [[ "$(psql_ -d "$DB" -c "select count(*) from information_schema.tables where table_schema = 'public'")" == 0 ]] \
  || { echo "restore: database $DB already has tables. Restore into a fresh stack (docker compose down -v, or another project name); this script never drops a database." >&2; exit 1; }
dc up --no-start app > /dev/null 2>&1 || true      # creates the volumes with the labels Compose expects, starts nothing
for v in attachments keys outbox; do
  left="$(docker run --rm --network none -v "${PROJECT}_${v}:/data:ro" --entrypoint sh "$HELPER" -c 'ls -A /data | wc -l' | tr -d ' ')"
  if [[ "$left" != 0 ]]; then
    if [[ $force_volumes -eq 1 ]]; then echo "volume $v holds $left entries: emptied (--force-volumes)"
    else echo "restore: volume ${PROJECT}_$v is not empty ($left entries). Restore into fresh volumes, or pass --force-volumes to empty the three file volumes first. Nothing was changed." >&2; exit 1; fi
  fi
done

echo "==> roles (attributes only; passwords come from deploy/.env in the migrate step)"
# The bootstrap role postgres already exists; every other role must not.
dc exec -T db psql -X -q -U postgres -v ON_ERROR_STOP=0 -f - < "$stage/globals.sql" 2>&1 | grep -Ev 'already exists|^$' || true

echo "==> database"
[[ -n "$(psql_ -c "select 1 from pg_database where datname = '$DB'")" ]] || psql_ -c "create database \"$DB\" template template0" > /dev/null
dc exec -T db pg_restore -U postgres -d "$DB" --exit-on-error < "$stage/db.dump"

fail=0
counts_got() {   # the row counts of every public table, as the manifest lists them
  local q; q="$(psql_ -d "$DB" -c "select string_agg(format('select %L as t, count(*) as n from public.%I', c.relname, c.relname), ' union all ' order by c.relname) from pg_class c where c.relnamespace = 'public'::regnamespace and c.relkind = 'r'")"
  psql_ -d "$DB" -c "select t || ' ' || n from ($q) x order by t"
}
verify_db() {    # verify_db <when>: the schema md5 and every row count against the manifest
  local when="$1" want got
  want="$(sed -n 's/^schema md5: //p' "$stage/manifest.txt")"
  got="$(dc exec -T db pg_dump -s -U postgres -d "$DB" | grep -Ev '^\\(un)?restrict ' | md5sum | cut -d' ' -f1)"
  if [[ "$want" == "$got" ]]; then echo "schema md5 $got: same ($when)"; else echo "schema md5 DIFFERS ($when): backup $want, restored $got"; fail=1; fi
  sed -n '/^## row counts/,/^## attachments/p' "$stage/manifest.txt" | sed '1d;$d' | sort > "$stage/counts.want"
  counts_got | sort > "$stage/counts.got"
  echo "row counts ($when), manifest | restored:"
  join -a1 -a2 -e MISSING -o 0,1.2,2.2 "$stage/counts.want" "$stage/counts.got" 2>/dev/null | awk '{ printf "  %-40s %12s | %-12s %s\n", $1, $2, $3, ($2 == $3 ? "" : "<- DIFFER") }'
  if diff -q "$stage/counts.want" "$stage/counts.got" > /dev/null; then echo "row counts: $(wc -l < "$stage/counts.got" | tr -d ' ') tables, all equal ($when)"; else echo "row counts DIFFER ($when)"; fail=1; fi
}

echo "==> verify BEFORE the migration job runs (schema and rows exactly as restored)"
verify_db "straight after pg_restore, before migrate"
if [[ $fail -ne 0 ]]; then echo "RESTORE FAILED VERIFICATION: the restored database does not match the backup's manifest; stopped before the migration job and the app (volumes untouched)"; exit 1; fi

echo "==> volumes"
for v in attachments keys outbox; do
  # --no-same-owner and --no-same-permissions: nothing in the archive chooses an owner or a mode; the files are made the app's (10001) and private (700/600) here, which is what the image sets up.
  docker run --rm -i --network none -v "${PROJECT}_${v}:/data" --entrypoint sh "$HELPER" -c 'umask 077; find /data -mindepth 1 -delete && tar -xzf - -C /data --no-same-owner --no-same-permissions && chown -R 10001:10001 /data && chmod 700 /data' < "$stage/$v.tgz"
done

echo "==> migrate (idempotent) and app"
dc up -d --wait --wait-timeout 1200      # the scanner's first health can take minutes: clamd loads a fresh signature database before it is healthy

echo "==> verify after the migration job and the app are up"
verify_db "after migrate"
sed -n '/^## attachments/,$p' "$stage/manifest.txt" | sed '1d' | sort > "$stage/att.want"
docker run --rm --network none -v "${PROJECT}_attachments:/data:ro" --entrypoint sh "$HELPER" -c 'cd /data && find . -type f | sort | while read -r f; do sha256sum "$f"; done' | sort > "$stage/att.got"
if diff -q "$stage/att.want" "$stage/att.got" > /dev/null; then echo "attachments: $(wc -l < "$stage/att.got" | tr -d ' ') files, every checksum equal"; else echo "attachments DIFFER:"; diff "$stage/att.want" "$stage/att.got" || true; fail=1; fi
# The exports root marker (W5.4): the export store writes exports/.portico-exports-root when it creates exports/, and the retention sweep refuses a directory without it, so an unmounted or
# emptied volume is never read as "nothing to keep". A backup that held it must bring it back; a restore that loses it would make the sweep refuse (or, worse, a hand-made directory pass).
if tar -tzf "$stage/attachments.tgz" | grep -qE '(^|/)exports/\.portico-exports-root$'; then
  m="$(docker run --rm --network none -v "${PROJECT}_attachments:/data:ro" --entrypoint sh "$HELPER" -c 'test -f /data/exports/.portico-exports-root && echo yes || echo no')"
  if [[ "$m" == yes ]]; then echo "exports root marker: present in the backup and present after the restore"; else echo "exports root marker: present in the backup but MISSING after the restore (DIFFER)"; fail=1; fi
else
  echo "exports root marker: not in the backup (this build has no export store yet, or it has not created exports/); nothing to check"
fi
own="$(docker run --rm --network none -v "${PROJECT}_keys:/data:ro" --entrypoint sh "$HELPER" -c 'stat -c "%u:%g %a" /data')"
echo "keys volume owner and mode: $own"; [[ "$own" == "10001:10001 700" ]] || { echo "keys volume ownership DIFFERS (want 10001:10001 700)"; fail=1; }
st="$(docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-app-1" 2>/dev/null || echo unknown)"
echo "app container health: $st"; [[ "$st" == healthy ]] || fail=1
if [[ $fail -eq 0 ]]; then echo "RESTORE VERIFIED"; else dc stop app > /dev/null 2>&1; echo "RESTORE FAILED VERIFICATION (the app was stopped: a stack that failed its check does not keep serving)"; exit 1; fi
