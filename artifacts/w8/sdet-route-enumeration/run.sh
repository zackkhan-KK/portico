#!/usr/bin/env bash
# Reproduces the runs of tests/Portico.Api.Tests/RouteEnumerationAuthzTests.cs (W8 route enumeration).
#
# RUN THIS ONLY IN A THROWAWAY WORKTREE. A mutant run applies a patch to src/ or tests/ in THIS tree and reverts it on exit; an
# interrupted run (kill -9, power loss) leaves the mutant behind. Do not run it in a tree that holds work you care about.
#
#   run.sh green   unmodified tree: all four facts pass                                                         expected exit 0
#   run.sh m1      M1  (src)   the PATCH decision route loses .RequireStaff(Reviewer)       -> B red             expected exit 1
#   run.sh m2      M2  (src)   one extra staff route with no matrix row                     -> A and B red
#   run.sh m3a     M3a (tests/authz/matrix.ts) a MAPPED row re-quoted, the reader cannot see it -> parse cross-check red (A, B)
#   run.sh m3b     M3b (tests/authz/matrix.ts) an UNMAPPED row (POST exports) re-quoted     -> parse cross-check red, and nothing else
#   run.sh m4      M4  (src)   the /assets/staff.js route removed, its allowlist entry stale -> A red
#   run.sh m5      M5  (test file) the row reader returns to end of file, not to the row's own brace -> C red
#   run.sh m6      M6  (test file) the row reader skips no strings and no comments          -> C red; A and B stay green
#   run.sh m7      M7  (tests/authz/matrix.ts) the PATCH row says viewer 'allow'            -> B red on the matrix pin
#   run.sh all     every mode above, logs to green.log, red-<mode>.log next to this script. Each run's exit code must be the
#                  expected one (green 0, the rest 1) AND its log must pass `verify` (below). Exits 0 only if all do; a
#                  DOCKER-UNREACHABLE (99) from any mode makes `all` exit 99; any other mismatch exits 1.
#   run.sh verify <mode> <logfile>
#                  checks one log: line 1 is a git sha, no compile/build error, the expected summary (green: all tests passed;
#                  red: Test Run Failed), every REQUIRED string for that mode present, every FORBIDDEN string absent. A compile
#                  error or a setup failure is therefore never accepted as a red. Exits 0 if the log is acceptable, else 4.
#
# MUTANT_PATCH=<file> run.sh <mode>   applies <file> instead of the mode's own patch. For checking the checker only (see verify).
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
MODES=(green m1 m2 m3a m3b m4 m5 m6 m7)
T='Portico.Api.Tests.RouteEnumerationAuthzTests'
PAT="PATCH /api/staff/submissions/{id}"

# What each mode's log must contain (REQ) and must not contain (NO), as fixed strings. One per line: "REQ|text" or "NO|text".
expectations() {
  case "$1" in
    green) cat <<EOF
REQ|Test Run Successful
REQ|Total tests: 4
REQ|Passed: 4
REQ|Passed $T.A_every_route
REQ|Passed $T.B_a_viewer
REQ|Passed $T.C_the_matrix_reader_takes
REQ|Passed $T.D_the_matrix_reader_refuses
NO|Failed $T
EOF
    ;;
    m1) cat <<EOF
REQ|Failed $T.B_a_viewer
REQ|VIEWER REACHED A ROUTE THE MATRIX SAYS IS 403: $PAT gave
REQ|Passed $T.A_every_route
REQ|Passed $T.C_the_matrix_reader_takes
REQ|Passed $T.D_the_matrix_reader_refuses
EOF
    ;;
    m2) cat <<EOF
REQ|Failed $T.A_every_route
REQ|Failed $T.B_a_viewer
REQ|ROUTE WITH NO MATRIX ROW: GET /api/staff/forms/_mutant is mapped under /api
REQ|STAFF ROUTE WITH NO MATRIX ROW: GET /api/staff/forms/_mutant
EOF
    ;;
    m3a) cat <<EOF
REQ|Failed $T.A_every_route
REQ|Failed $T.B_a_viewer
REQ|MATRIX PARSE MISMATCH: tests/authz/matrix.ts has 22 lines that look like a row key but the reader parsed 21 rows
EOF
    ;;
    m3b) cat <<EOF
REQ|Failed $T.A_every_route
REQ|Failed $T.B_a_viewer
REQ|MATRIX PARSE MISMATCH: tests/authz/matrix.ts has 22 lines that look like a row key but the reader parsed 21 rows
NO|NO MATRIX ROW
NO|STALE
NO|UNLISTED
EOF
    ;;
    m4) cat <<EOF
REQ|Failed $T.A_every_route
REQ|STALE ALLOWLIST ENTRY: 'GET /assets/staff.js' matches no mapped route
REQ|Passed $T.B_a_viewer
REQ|Passed $T.C_the_matrix_reader_takes
EOF
    ;;
    m5) cat <<EOF
REQ|Failed $T.C_the_matrix_reader_takes
REQ|Assert.DoesNotContain() Failure
REQ|Passed $T.A_every_route
REQ|Passed $T.B_a_viewer
REQ|Passed $T.D_the_matrix_reader_refuses
EOF
    ;;
    m6) cat <<EOF
REQ|Failed $T.C_the_matrix_reader_takes
REQ|matrix row for a is a /api/staff route but has no 'expect: staff(viewer, reviewer, admin)' call
REQ|Passed $T.A_every_route
REQ|Passed $T.B_a_viewer
REQ|Passed $T.D_the_matrix_reader_refuses
EOF
    ;;
    m7) cat <<EOF
REQ|Failed $T.B_a_viewer
REQ|MATRIX PIN: the matrix row for $PAT says viewer allow, expected 403
REQ|Passed $T.A_every_route
REQ|Passed $T.C_the_matrix_reader_takes
EOF
    ;;
    *) return 1 ;;
  esac
}

verify_log() {   # verify_log <mode> <logfile>
  local mode="$1" log="$2" bad=0 line kind text
  [[ -r "$log" ]] || { echo "verify: cannot read $log"; return 4; }
  if ! head -n1 "$log" | grep -qE '^[0-9a-f]{40}$'; then echo "verify: line 1 of $log is not a git sha"; bad=1; fi
  if grep -qE "error CS[0-9]+|Build FAILED|Failed to build|MSB[0-9]+: " "$log"; then echo "verify: $log has a compile/build error"; bad=1; fi
  if [[ "$mode" != green ]] && ! grep -qF "Test Run Failed" "$log"; then echo "verify: $log has no 'Test Run Failed'"; bad=1; fi
  while IFS= read -r line; do
    [[ -z "$line" ]] && continue
    kind="${line%%|*}"; text="${line#*|}"
    case "$kind" in
      REQ) grep -qF -- "$text" "$log" || { echo "verify: $log is missing required text: $text"; bad=1; } ;;
      NO)  ! grep -qF -- "$text" "$log" || { echo "verify: $log contains forbidden text: $text"; bad=1; } ;;
    esac
  done < <(expectations "$mode")
  [[ $bad -eq 0 ]] && return 0 || return 4
}

if [[ "${1:-}" == "verify" ]]; then
  verify_log "${2:?usage: run.sh verify <mode> <logfile>}" "${3:?usage: run.sh verify <mode> <logfile>}"; exit $?
fi

if [[ "${1:-}" == "all" ]]; then
  overall=0
  for m in "${MODES[@]}"; do
    name="$m"; [[ "$m" != green ]] && name="red-$m"
    want=1; [[ "$m" == green ]] && want=0
    "$0" "$m" > "$HERE/$name.log" 2>&1; got=$?
    if [[ $got -eq 99 ]]; then verdict="DOCKER-UNREACHABLE"; overall=99
    elif [[ $got -ne $want ]]; then verdict="UNEXPECTED EXIT"; [[ $overall -eq 0 ]] && overall=1
    elif ! why="$(verify_log "$m" "$HERE/$name.log")"; then verdict="LOG REJECTED: $(tr '\n' ';' <<<"$why")"; [[ $overall -eq 0 ]] && overall=1
    else verdict="as expected, log verified"; fi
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
  m1)  patch="$HERE/mutants/M1-remove-reviewer-guard-on-patch.patch" ;;
  m2)  patch="$HERE/mutants/M2-extra-route-no-matrix-row.patch" ;;
  m3a) patch="$HERE/mutants/M3a-requote-mapped-row.patch" ;;
  m3b) patch="$HERE/mutants/M3b-requote-unmapped-row.patch" ;;
  m4)  patch="$HERE/mutants/M4-remove-assets-staff-js-route.patch" ;;
  m5)  patch="$HERE/mutants/M5-row-literal-runs-to-end-of-file.patch" ;;
  m6)  patch="$HERE/mutants/M6-reader-skips-no-strings-or-comments.patch" ;;
  m7)  patch="$HERE/mutants/M7-loosen-patch-row-viewer-cell.patch" ;;
  *) echo "usage: run.sh ${MODES[*]}|all|verify" >&2; exit 2 ;;
esac
if [[ -n "${MUTANT_PATCH:-}" ]]; then patch="$MUTANT_PATCH"; echo "# MUTANT_PATCH override in use (checking the checker, not evidence)"; fi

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
