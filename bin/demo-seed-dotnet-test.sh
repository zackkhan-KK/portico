#!/usr/bin/env bash
# W10 evidence: the whole .NET test project, including DemoProfileTests. Writes artifacts/demo-seed/<short sha>-dotnet-test.log; its first line is `git rev-parse HEAD`.
#   bin/demo-seed-dotnet-test.sh
# The integration tests start their own Postgres container through Testcontainers, so Docker must be reachable (a permission decision for whoever runs this).
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
HEAD_SHA="$(git rev-parse HEAD)"
LOG_DIR="artifacts/demo-seed"
LOG="$LOG_DIR/${HEAD_SHA:0:8}-dotnet-test.log"
mkdir -p "$LOG_DIR"
ROOT="$PWD"
# The worktree and temp directories are cut from every path in the log, so it holds relative paths and basenames only.
scrub() { sed -E -e "s#${ROOT}/##g" -e "s#${ROOT#/private}/##g" -e 's#(/private)?/var/folders/[^/ ]+/[^/ ]+/T/+##g' -e "s#(/private)?${TMPDIR:-/tmp}/+##g"; }
{
  echo "$HEAD_SHA"
  echo "tree state (src tests db bin): $( [[ -z "$(git status --porcelain -- src tests db bin)" ]] && echo clean || echo DIRTY )"
  echo "started $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "\$ dotnet test Portico.slnx"
  dotnet test Portico.slnx -nologo 2>&1 | grep -v NU1900
  rc="${PIPESTATUS[0]}"
  echo "dotnet test exit status $rc"
  echo "finished $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  exit "$rc"
} 2>&1 | scrub | tee "$LOG"
exit "${PIPESTATUS[0]}"
