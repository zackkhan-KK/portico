#!/usr/bin/env bash
# Builds the source tree a proof runs against: `git archive <ref>` (what is built and served) with deploy/ and tests/fixtures/serve-othercity.sql taken from THIS checkout's
# HEAD, and a .proof-source file that deploy/proof/prove.sh writes into every log as the tree's label, so the label is generated, never typed. The label names the ref, its sha,
# the sha256 of the archive that was extracted, and the HEAD the deploy/ files came from. A tree is built for testing only: nothing is merged or checked out.
#   deploy/proof/make-tree.sh <git ref> <empty destination directory>
set -euo pipefail
cd "$(dirname "$0")/../.."
ref="${1:?git ref}"; dest="${2:?destination directory}"
[[ -z "$(git status --porcelain -- deploy tests/fixtures)" ]] || { echo "deploy/ or tests/fixtures has uncommitted changes: commit first, the label names HEAD" >&2; exit 1; }
mkdir -p "$dest"
[[ -z "$(ls -A "$dest")" ]] || { echo "$dest is not empty" >&2; exit 1; }
tarfile="$(mktemp "${TMPDIR:-/tmp}/proof-tree.XXXXXX")"
git archive "$ref" > "$tarfile"
asha="$(shasum -a 256 "$tarfile" | cut -d' ' -f1)"
tar -x -C "$dest" -f "$tarfile"; rm -f "$tarfile"
git archive HEAD deploy tests/fixtures/serve-othercity.sql | tar -x -C "$dest"
note=""
# The Dockerfile copies design/ (main's csproj embeds design/portico-tokens.json). An older line has no such directory and no csproj reference to it: give it an empty one.
if [[ ! -d "$dest/design" ]]; then mkdir "$dest/design"; note="; $ref has no design/ (its csproj does not use it): an empty one added"; fi
printf 'git archive %s (%s, archive sha256 %s), with deploy/ and tests/fixtures/serve-othercity.sql from %s%s\n' "$ref" "$(git rev-parse "$ref")" "$asha" "$(git rev-parse HEAD)" "$note" > "$dest/.proof-source"
cat "$dest/.proof-source"
