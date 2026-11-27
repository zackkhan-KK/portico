#!/usr/bin/env bash
# A RED record: the harness spec run against the OLD version of the thing it guards, taken from git, never from a hand-edited copy.
#   usage: red-from-git.sh <log> <spec path under tests/> <ENV VAR the spec reads> <commit> <path in that commit> [extra files whose sha256 is recorded...]
#   env:   IN_PLACE=1  write the old file NEXT TO the current one (<name>-old-tmp.<ext>, removed afterwards) instead of into a temp directory: for scripts that find the
#                      repository relative to their own location (the ledger red script)
# The old file is handed to the spec through the environment variable and recorded by sha256; the log is generated in its final form (runspec.sh).
set -u
here="$(cd "$(dirname "$0")" && pwd)"
cd "$here/../../../.." || exit 1
log=$1; spec=$2; var=$3; commit=$4; path=$5; shift 5
if [[ "${IN_PLACE:-}" == 1 ]]; then
  old="${path%.*}-old-tmp.${path##*.}"
else
  d=$(mktemp -d "${TMPDIR:-/tmp}/red-from-git.XXXXXX"); old="$d/$(basename "$path")"
fi
git show "$commit:$path" > "$old" || { echo "cannot read $path at $commit" >&2; exit 1; }
chmod +x "$old"
export "$var=$PWD/$old"; [[ "$old" == /* ]] && export "$var=$old"
"$here/runspec.sh" "$log" "$spec" "$old" "$@"
printf '(old version: %s at %s)\n' "$path" "$commit" >> "$log"
[[ "${IN_PLACE:-}" == 1 ]] && rm "$old"
# the old ledger-red script made ./a when it was handed the spec's arguments: remove untracked leftovers of that exact kind
git status --porcelain | grep -E '^\?\? (a|b)/$' | sed 's/^?? //' | while read -r junk; do rm -r "$junk"; done
exit 0
