#!/usr/bin/env bash
# After db/tests/mutation-ledger-red.sh: keep its ledger-red.txt and the per-case .out files, drop the gate run directories (runs-*, about 100 MB), and write absolute
# local paths as <repo>/<tmp>/<home>. This is the ONLY processing the ledger-red directory gets; it is mechanical and listed in artifacts/w6/followup-2/README.md.
#   usage: tidy-ledger-red.sh <ledger-red out dir>
set -u
dir=${1:?out dir}
repo="$(cd "$(dirname "$0")/../../../.." && pwd)"
cd "$dir" || exit 1
for d in runs-*; do [[ -d "$d" ]] && rm -r "$d"; done
for f in *.out ledger-red.txt; do
  sed -E -e "s#$repo#<repo>#g" -e 's#/private/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g' -e 's#/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g' -e 's#/(private/)?tmp/claude-[0-9]*#<tmp>#g' -e 's#/Users/[A-Za-z0-9._-]*#<home>#g' "$f" > "$f.new" && mv "$f.new" "$f"
done
grep -l "/Users/\|claude-501\|/var/folders" ./* 2>/dev/null
du -sh . | cut -f1
