#!/bin/bash
# Records a RED run: the HEAD, `git status --porcelain` (untracked files included; it must be empty, so the sha names exactly what ran), the command, and what it printed.
#   artifacts/w2/w2.4/scripts/stamp-red.sh <out file> <what this shows> -- <command...>
# Run from anywhere inside the repository. The command's own exit status is recorded, never hidden.
cd "$(dirname "$0")/../../../.." || exit 1
out="$1"; what="$2"; shift 3
state="$(git status --porcelain --untracked-files=normal -- . ':(exclude)artifacts/w2/w2.4/red' ':(exclude)artifacts/w2/w2.4/green' ':(exclude)artifacts/w2/w2.4/final')"
[ -z "$state" ] || { echo "the tree is not clean, so the sha would not name what ran:"; echo "$state"; exit 1; }
mkdir -p "$(dirname "$out")"
{ git rev-parse HEAD
  echo "git status --porcelain (untracked files included, red/ and green/ excluded): clean"
  echo "what: $what"
  echo "command: $*"
  echo
  run="$("$@" 2>&1; echo "exit: $?")"          # the command's own status, taken before anything else runs
  grep -v "warning" <<<"$run" | cut -c1-400
} > "$out"
tail -4 "$out"
