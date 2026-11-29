#!/usr/bin/env bash
# Reproduces the runs of tests/Portico.Api.Tests/RouteEnumerationAuthzTests.cs (W8 route enumeration).
#
# RUN THIS ONLY IN A THROWAWAY WORKTREE. A mutant run applies a patch to src/ or tests/ in THIS tree and reverts it on exit; an
# interrupted run (kill -9, power loss) leaves the mutant behind. Do not run it in a tree that holds work you care about.
#
#   run.sh green   unmodified tree: all three facts must pass                                                  expected exit 0
#   run.sh m1      M1 (src):   the PATCH decision route loses .RequireStaff(Reviewer)        -> fact B red    expected exit 1
#   run.sh m2      M2 (src):   one extra staff route with no matrix row                      -> facts A and B red
#   run.sh m3      M3 (tests/authz/matrix.ts): one row re-quoted so the reader cannot see it -> matrix cross-check red (A, B)
#   run.sh m4      M4 (src):   the /assets/staff.js route removed, its allowlist entry stale  -> fact A red (stale entry)
#   run.sh m5      M5 (tests/Portico.Api.Tests/RouteEnumerationAuthzTests.cs): the row reader runs past its row -> fact C red
#   run.sh all     all six, written to green.log, red-m1.log ... red-m5.log next to this script. Exits 0 only if every mode
#                  exited as expected (green 0, m1..m5 1). A DOCKER-UNREACHABLE (99) from any mode makes `all` exit 99.
#
# FIRST LINE of every run's output is `git rev-parse HEAD`: the commit the run is stamped to. The tree must be clean in src/, api/,
# db/migrations/ and tests/ BEFORE the mutant is applied (the run refuses otherwise) and is checked clean AGAIN after the revert
# (printed as "# tree clean after revert"; the run exits 3 if it is not). No mutant is ever committed: only the .patch files are.
#
# Needs a reachable Docker daemon (PorticoFixture uses Testcontainers). If Docker is unreachable the run prints
# DOCKER-UNREACHABLE and exits 99: that output is a setup failure, not red evidence.
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../../.." && pwd)"
cd "$ROOT"

GUARDED=(src api db/migrations tests)

if [[ "${1:-}" == "all" ]]; then
  overall=0
  for m in green m1 m2 m3 m4 m5; do
    name="$m"; [[ "$m" != green ]] && name="red-$m"
    want=1; [[ "$m" == green ]] && want=0
    "$0" "$m" > "$HERE/$name.log" 2>&1; got=$?
    if [[ $got -eq 99 ]]; then verdict="DOCKER-UNREACHABLE"; overall=99
    elif [[ $got -ne $want ]]; then verdict="UNEXPECTED"; [[ $overall -eq 0 ]] && overall=1
    else verdict="as expected"; fi
    echo "$m exit=$got want=$want  $verdict" >&2
  done
  exit "$overall"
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
  m3) patch="$HERE/mutants/M3-requote-one-matrix-row.patch" ;;
  m4) patch="$HERE/mutants/M4-remove-assets-staff-js-route.patch" ;;
  m5) patch="$HERE/mutants/M5-row-literal-runs-to-end-of-file.patch" ;;
  *) echo "usage: run.sh green|m1|m2|m3|m4|m5|all" >&2; exit 2 ;;
esac

if [[ -n "$(git status --porcelain -- "${GUARDED[@]}")" ]]; then
  echo "REFUSING: ${GUARDED[*]} is not clean before the run:"; git status --porcelain -- "${GUARDED[@]}"; exit 2
fi
echo "# tree clean before: yes (${GUARDED[*]})"

finish() {
  [[ -n "$patch" ]] && { git apply -R "$patch" 2>/dev/null || git checkout -- "${GUARDED[@]}"; }
  if [[ -z "$(git status --porcelain -- "${GUARDED[@]}")" ]]; then echo "# tree clean after revert: yes"
  else echo "# tree clean after revert: NO"; git status --porcelain -- "${GUARDED[@]}"; trap - EXIT; exit 3; fi
}
trap finish EXIT

if [[ -n "$patch" ]]; then
  echo "# mutant patch: ${patch#"$ROOT"/}  sha256 $(shasum -a 256 "$patch" | cut -d' ' -f1)"
  git apply --check "$patch" || { echo "mutant patch does not apply to this tree"; patch=""; exit 2; }
  git apply "$patch"
  echo "# mutant applied; diff stat:"; git diff --stat -- "${GUARDED[@]}" | sed 's/^/#   /'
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
