#!/usr/bin/env bash
# Encrypted backup of a running Portico stack. NOTHING leaves the VM unencrypted: the output directory holds two age files and nothing else.
#   deploy/backup.sh <backup dir>         (the directory must not exist yet; it is created mode 700, its files mode 600)
# Needs `age` (apt install age) on the VM, and TWO recipient files of PUBLIC keys: only public keys are on the VM; the matching identities (private keys) are held OFF it.
#   PORTICO_BACKUP_RECIPIENTS   (required) recipients of data.tar.age:    the database, the role definitions, the attachments and the outbox, with the manifest and its checksums
#   PORTICO_KEYRING_RECIPIENTS  (required) recipients of keyring.tar.age: the data-protection key ring, in an artefact of its own, for a DIFFERENT holder.
#   The two files must name different recipients (refused otherwise): whoever can read the data cannot, by that alone, read what the key ring protects (staff TOTP secrets and
#   session cookies are protected with it), and the reverse.
# env also: PORTICO_ENV_FILE (default deploy/.env), PORTICO_PROJECT (default COMPOSE_PROJECT_NAME from the env file, else portico),
#      PORTICO_COMPOSE_EXTRA (extra `-f file` arguments, used only by the local proofs), PORTICO_BACKUP_STAGING (where the plaintext is assembled; default $TMPDIR or /tmp: put it on a
#      tmpfs such as /dev/shm if the VM has the memory), PORTICO_HELPER_IMAGE (the image the volume copies run in; default the digest-pinned postgres 16 of compose.yaml)
# What is inside data.tar.age (one tar stream):
#   db.dump           pg_dump -Fc of the application database, taken at ONE snapshot   globals.sql   roles and their attributes, NO password hashes
#   attachments.tgz   outbox.tgz                                                       manifest.txt  row counts of every public table (the SAME snapshot as the dump), schema md5,
#                                                                                      sha256 of every file IN THE ARCHIVE (not the live volume)
#   SHA256SUMS        checksums of all of the above and of keys.tgz (which is in keyring.tar.age). It is inside the encryption, so it cannot be swapped without the key.
# restore.sh decrypts first, then checks SHA256SUMS, and refuses a file that does not decrypt (a wrong key or a changed byte: age authenticates every chunk).
# What age does NOT give: it does not say who made a file. Anyone holding the PUBLIC recipient can make a valid archive. If that is in the threat model, keep the recipient files
# as private as the identities, and verify the sha256 of the two .age files you take off the VM against a copy you made there (deploy/README.md, "Backups").
# The export store's root marker (exports/.portico-exports-root, W5.4) is an ordinary file in the attachments volume and travels with it; restore.sh checks it comes back. Mount the data
# volume at the attachments/data ROOT, never at exports/ itself: a volume mounted at exports/ that is empty or unmounted would look like an export directory with nothing to keep. If a
# deployment must mount at exports/, put the marker there once by hand:  docker compose exec app touch /data/attachments/exports/.portico-exports-root
# A running stack is backed up without stopping it: the dump and the counts are one snapshot; the volumes are copied just after, so a file stored in between is in the volume and
# not in the dump (an orphan: harmless) and never the other way round.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${1:?usage: deploy/backup.sh <backup dir>}"
ENVF="${PORTICO_ENV_FILE:-$HERE/.env}"
[[ -f "$ENVF" ]] || { echo "backup: $ENVF not found (PORTICO_ENV_FILE)" >&2; exit 64; }
envval() { sed -n "s/^$1=//p" "$ENVF" | head -1; }
PROJECT="${PORTICO_PROJECT:-$(envval COMPOSE_PROJECT_NAME)}"; PROJECT="${PROJECT:-portico}"
DB="$(envval POSTGRES_DB)"; [[ -n "$DB" ]] || { echo "backup: POSTGRES_DB is not set in $ENVF" >&2; exit 64; }
HELPER="${PORTICO_HELPER_IMAGE:-postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5}"
command -v age > /dev/null || { echo "backup: age is not installed (apt install age): a backup is never written unencrypted" >&2; exit 64; }
DATA_R="${PORTICO_BACKUP_RECIPIENTS:-}"; KEY_R="${PORTICO_KEYRING_RECIPIENTS:-}"
[[ -s "$DATA_R" ]] || { echo "backup: PORTICO_BACKUP_RECIPIENTS must name a file of age recipients (public keys)" >&2; exit 64; }
[[ -s "$KEY_R" ]] || { echo "backup: PORTICO_KEYRING_RECIPIENTS must name a file of age recipients (public keys)" >&2; exit 64; }
if [[ "$(grep -hE '^[^#[:space:]]' "$DATA_R" | sort -u)" == "$(grep -hE '^[^#[:space:]]' "$KEY_R" | sort -u)" ]] \
   || [[ -n "$(comm -12 <(grep -hE '^[^#[:space:]]' "$DATA_R" | sort -u) <(grep -hE '^[^#[:space:]]' "$KEY_R" | sort -u))" ]]; then
  echo "backup: the data and key ring recipient files share a recipient: they must be held by different people or devices" >&2; exit 64
fi
if grep -qE 'AGE-SECRET-KEY-' "$DATA_R" "$KEY_R"; then echo "backup: a recipient file holds a PRIVATE key (AGE-SECRET-KEY-): only public keys belong on the VM" >&2; exit 64; fi
sha256() { if command -v sha256sum > /dev/null; then sha256sum "$@"; else shasum -a 256 "$@"; fi; }
# shellcheck disable=SC2206
dc() { docker compose -p "$PROJECT" -f "$HERE/compose.yaml" ${PORTICO_COMPOSE_EXTRA:-} --env-file "$ENVF" "$@"; }
[[ ! -e "$out" ]] || { echo "backup: $out exists; a backup never overwrites another" >&2; exit 64; }
umask 077
dc exec -T db true 2>/dev/null || { echo "backup: the db service of project $PROJECT is not running" >&2; exit 1; }
mkdir -p "$out"; out="$(cd "$out" && pwd)"
# The plaintext is assembled in memory-backed storage (/dev/shm) when there is room for it (the volumes plus the database, with a margin), else in the temp directory: it never sits on disk
# longer than it must, and is removed when this script ends.
if [[ -z "${PORTICO_BACKUP_STAGING:-}" && -d /dev/shm ]]; then
  need_kb=$(( $(docker run --rm --network none -v "${PROJECT}_attachments:/a:ro" -v "${PROJECT}_outbox:/o:ro" --entrypoint sh "$HELPER" -c 'du -sk /a /o | awk "{s+=\$1} END {print s}"' 2> /dev/null || echo 0) * 2 + 262144 ))
  have_kb="$(df -Pk /dev/shm 2> /dev/null | awk 'NR==2 {print $4}')"
  [[ "${have_kb:-0}" -gt "$need_kb" ]] && PORTICO_BACKUP_STAGING=/dev/shm
fi
stage="$(mktemp -d "${PORTICO_BACKUP_STAGING:-${TMPDIR:-/tmp}}/portico-backup.XXXXXX")"
trap 'rm -rf "$stage"' EXIT   # the plaintext exists only here, only until this script ends

echo "==> database (one snapshot: the dump, the schema checksum and the row counts)"
# One psql session holds a REPEATABLE READ transaction open and exports its snapshot; pg_dump (twice) and the counts all read THAT snapshot, so the manifest describes the dump exactly,
# whatever the running app writes meanwhile.
dc exec -T db bash -s -- "$DB" > "$stage/db.dump" <<'EOS'
set -euo pipefail
DB="$1"; export PGUSER=postgres
d="$(mktemp -d)"; mkfifo "$d/in" "$d/out"
psql -X -q -At -v ON_ERROR_STOP=1 -d "$DB" < "$d/in" > "$d/out" &
exec 3> "$d/in" 4< "$d/out"
echo "begin isolation level repeatable read read only;" >&3
echo "select pg_export_snapshot();" >&3
read -r snap <&4
pg_dump -Fc --snapshot="$snap" "$DB"
{
  echo "schema md5: $(pg_dump -s --snapshot="$snap" -d "$DB" | grep -Ev '^\\(un)?restrict ' | md5sum | cut -d' ' -f1)"
  echo "postgres: $(psql -X -At -d "$DB" -c 'show server_version')"
  echo "## row counts (public tables, exact, at the dump's snapshot)"
} > /tmp/portico-backup.manifest-part
cat >&3 <<'SQL'
select string_agg(format('select %L as t, count(*) as n from public.%I', c.relname, c.relname), ' union all ' order by c.relname) as q from pg_class c where c.relnamespace = 'public'::regnamespace and c.relkind = 'r' \gset
select t || ' ' || n from (:q) x order by t;
\echo @@END@@
SQL
while read -r line <&4; do [[ "$line" == "@@END@@" ]] && break; echo "$line" >> /tmp/portico-backup.manifest-part; done
echo "rollback;" >&3; exec 3>&-; wait
EOS
dc exec -T db pg_dumpall -U postgres --globals-only --no-role-passwords > "$stage/globals.sql"
dc exec -T db sh -c 'cat /tmp/portico-backup.manifest-part; rm -f /tmp/portico-backup.manifest-part' > "$stage/manifest-db.txt"
[[ -s "$stage/db.dump" && "$(head -c 5 "$stage/db.dump")" == PGDMP ]] || { echo "backup: the database dump is empty or not a pg_dump archive" >&2; exit 1; }

echo "==> volumes (tar to a pipe: the files are written by this user, never by a root container)"
for v in attachments keys outbox; do
  docker run --rm --network none -v "${PROJECT}_${v}:/data:ro" --entrypoint tar "$HELPER" -czf - --numeric-owner -C /data . > "$stage/$v.tgz"
done

echo "==> manifest"
{
  echo "portico backup"
  echo "taken (UTC): $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "project: $PROJECT; database: $DB"
  echo "exports root marker (exports/.portico-exports-root, W5.4) in attachments.tgz: $(tar -tzf "$stage/attachments.tgz" | grep -qE '(^|/)exports/\.portico-exports-root$' && echo yes || echo no)"
  cat "$stage/manifest-db.txt"
  echo "## attachments (sha256 of every file in attachments.tgz, read from the archive)"
  docker run --rm -i --network none --entrypoint sh "$HELPER" -c 'mkdir /t && tar -xzf - -C /t --no-same-owner --no-same-permissions && cd /t && find . -type f | sort | while read -r f; do sha256sum "$f"; done' < "$stage/attachments.tgz"
} > "$stage/manifest.txt"
rm -f "$stage/manifest-db.txt"
( cd "$stage" && sha256 db.dump globals.sql attachments.tgz keys.tgz outbox.tgz manifest.txt > SHA256SUMS )

echo "==> encrypt (age): data.tar.age and keyring.tar.age"
tar -cf - -C "$stage" db.dump globals.sql attachments.tgz outbox.tgz manifest.txt SHA256SUMS | age -R "$DATA_R" > "$out/data.tar.age"
tar -cf - -C "$stage" keys.tgz | age -R "$KEY_R" > "$out/keyring.tar.age"
chmod 600 "$out"/*
echo "backup written to $out (encrypted; the keys to open it are not on this VM)"
ls -l "$out" | sed -n '2,$p'
echo "sha256 of what leaves the VM (keep a copy here and compare it where the files arrive):"; ( cd "$out" && sha256 data.tar.age keyring.tar.age )
