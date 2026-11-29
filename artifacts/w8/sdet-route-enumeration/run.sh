#!/usr/bin/env bash
# Reproduces the three runs of tests/Portico.Api.Tests/RouteEnumerationAuthzTests.cs (W8 route enumeration).
#
#   run.sh green   unmodified tree: both facts must pass
#   run.sh m1      mutant M1 (mutants/M1-*.patch): the PATCH decision route loses .RequireStaff(Reviewer); fact B must go red naming it
#   run.sh m2      mutant M2 (mutants/M2-*.patch): one extra staff route with no matrix row; fact A must go red naming it
#   run.sh all     the three above, written to green.log, red-m1.log, red-m2.log next to this script
#
# FIRST LINE of every run's output is `git rev-parse HEAD`: the commit the run is stamped to. A mutant run applies
# its patch to src/ in THIS tree and reverts it on exit (trap); src/ must be clean before it starts, and the run prints
# whether it is clean again afterwards. The patch is never committed.
#
# Needs a reachable Docker daemon (PorticoFixture uses Testcontainers). If Docker is unreachable the run prints
# DOCKER-UNREACHABLE and exits 99: that output is a setup failure, not red evidence.
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../../.." && pwd)"
cd "$ROOT"

if [[ "${1:-}" == "all" ]]; then
  rc=0
  for m in green m1 m2; do
    name="$m"; [[ "$m" != green ]] && name="red-$m"
    "$0" "$m" > "$HERE/$name.log" 2>&1; echo "$m exit=$?" >&2
  done
  exit 0
fi

mode="${1:-green}"
git rev-parse HEAD
echo "# mode: $mode"
echo "# date: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
echo "# test: tests/Portico.Api.Tests/RouteEnumerationAuthzTests.cs"

patch=""
case "$mode" in
  green) ;;
  m1) patch="$HERE/mutants/M1-remove-reviewer-guard-on-patch.patch" ;;
  m2) patch="$HERE/mutants/M2-extra-route-no-matrix-row.patch" ;;
  *) echo "usage: run.sh green|m1|m2|all" >&2; exit 2 ;;
esac

if ! git diff --quiet -- src api db/migrations || [[ -n "$(git status --porcelain -- src api db/migrations)" ]]; then
  echo "REFUSING: src/, api/ or db/migrations/ is not clean before the run"; exit 2
fi

if [[ -n "$patch" ]]; then
  echo "# mutant patch: ${patch#"$ROOT"/}  sha256 $(shasum -a 256 "$patch" | cut -d' ' -f1)"
  git apply --check "$patch" || { echo "mutant patch does not apply to this tree"; exit 2; }
  trap 'git apply -R "$patch" 2>/dev/null || git checkout -- src; if git diff --quiet -- src; then echo "# src/ reverted: clean"; else echo "# WARNING: src/ is NOT clean after revert"; fi' EXIT
  git apply "$patch"
  echo "# mutant applied; diff stat:"; git diff --stat -- src | sed 's/^/#   /'
fi

echo "# cmd: dotnet test tests/Portico.Api.Tests --filter FullyQualifiedName~RouteEnumerationAuthzTests --logger \"console;verbosity=normal\""
out="$(mktemp "${TMPDIR:-/tmp}/route-enum.XXXXXX")"
dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~RouteEnumerationAuthzTests" --logger "console;verbosity=normal" 2>&1 | tee "$out"
rc=${PIPESTATUS[0]}
if grep -qiE "Docker is either not running|Docker.DotNet.DockerApiException|Cannot connect to Docker|permission denied while trying to connect to the docker|DockerUnavailable|No such host|Connection refused" "$out"; then
  echo "# DOCKER-UNREACHABLE or fixture error: this run is NOT evidence"; rm -f "$out"; exit 99
fi
rm -f "$out"
echo "# dotnet test exit code: $rc"
exit "$rc"
