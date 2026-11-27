#!/usr/bin/env bash
# Builds the source tree a proof runs against: `git archive <ref>` (what is built and served) with deploy/ and tests/fixtures/serve-othercity.sql taken from THIS checkout's
# HEAD, and a .proof-source file that deploy/proof/prove.sh writes into every log as the tree's label, so the label is generated, never typed.
#   deploy/proof/make-tree.sh <git ref> <empty destination directory>
set -euo pipefail
cd "$(dirname "$0")/../.."
ref="${1:?git ref}"; dest="${2:?destination directory}"
[[ -z "$(git status --porcelain -- deploy tests/fixtures)" ]] || { echo "deploy/ or tests/fixtures has uncommitted changes: commit first, the label names HEAD" >&2; exit 1; }
mkdir -p "$dest"
[[ -z "$(ls -A "$dest")" ]] || { echo "$dest is not empty" >&2; exit 1; }
git archive "$ref" | tar -x -C "$dest"
git archive HEAD deploy tests/fixtures/serve-othercity.sql | tar -x -C "$dest"
printf 'git archive %s (%s), with deploy/ and tests/fixtures/serve-othercity.sql from %s\n' "$ref" "$(git rev-parse "$ref")" "$(git rev-parse HEAD)" > "$dest/.proof-source"
cat "$dest/.proof-source"
