#!/usr/bin/env bash
# One dotnet-suite evidence log for w3/w8-reds.
#
#   artifacts/w3/w8-reds/run-dotnet.sh <log name> [<dotnet test --filter expression>]
#
# The log is artifacts/w3/w8-reds/<log name>.log; its FIRST line is `git rev-parse HEAD`. REFUSES to run when src/, tests/ or db/ differ
# from HEAD. A build failure stops with exit 7 and a log that says nothing was tested. Needs the Docker socket (Testcontainers starts and
# reaps its own Postgres), so run it outside a restrictive sandbox.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
name="${1:?usage: run-dotnet.sh <log name> [filter]}"
filter="${2:-}"
if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first)." >&2; exit 3
fi
out="artifacts/w3/w8-reds/${name}.log"
build_log="$(mktemp)"
if ! dotnet build tests/Portico.Api.Tests -v q > "$build_log" 2>&1; then
  { git rev-parse HEAD; echo "# BUILD FAILED: nothing was tested"; cat "$build_log"; } > "$out"; echo "BUILD FAILED: see $out" >&2; exit 7
fi
args=(tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s --logger "console;verbosity=normal")
[ -n "$filter" ] && args+=(--filter "$filter")
{
  git rev-parse HEAD
  echo "# filter: ${filter:-<none: whole suite>}"
  echo "# command: dotnet test ${args[*]}"
  dotnet test "${args[@]}" 2>&1 | grep -vE '^\s+Passed ' | sed -E "s#$PWD#<repo>#g"
  echo "exit=${PIPESTATUS[0]}"
} > "$out"
tail -6 "$out"
grep -q '^exit=0$' "$out"
