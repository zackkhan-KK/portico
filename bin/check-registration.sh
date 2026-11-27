#!/usr/bin/env bash
# Registration guard. A test file that nothing runs is worse than no test: it reads as
# coverage. This fails (exit 1) when any of these is true:
#
#   db/tests    a *.sql that is not named *_test.sql, or a *_test.sql that is missing from the
#               SUITES list in setup.sh, from a `run_suite` line in the CI workflow, or from a
#               `run_suite` line in bin/status.sh; or whose expected pass count differs between
#               those three places. A db/tests/*rollback*.sh script that no enabled CI step runs.
#   tests/      a Playwright test file (*.spec|test.[cm]?[jt]sx?, so .spec.ts, .spec.tsx, .test.ts
#               and friends) under a directory that is not the testDir of a Playwright project in
#               tests/playwright.config.ts, or whose project the CI workflow never runs
#               (--project=<name>). The config must not use testMatch or testIgnore (the guard does
#               not evaluate them, so their presence is a failure rather than a silent gap).
#   .NET        a *.Tests.csproj, *.Test.csproj or *Tests.csproj that Portico.slnx does not list.
#   nothing     zero db suites, zero specs, zero test projects, zero SUITES / CI run_suite / status
#               run_suite entries or zero Playwright projects found: an empty scan is a failure,
#               never a pass.
#
# CI is read as the ENABLED steps only: comment lines, trailing ` # ...` comments, steps with
# `if: false` and jobs with `if: false` are dropped before anything is looked up in it.
#
# Candidate files are enumerated with `git ls-files --cached --others --exclude-standard`, so
# ignored paths (agent worktrees, node_modules, bin/obj, graphify-out) are never considered.
#
# Matching is by exact field or fixed string on the real registration lines (comments never
# count), never by a regex substring of the whole file.
#
# KNOWN LIMITS (documented, not silent):
#   - The workflow path is hard-coded: .github/workflows/portico-tests.yml. A second workflow is not read.
#   - Playwright projects are read with one regex, so each must be written on one line as
#     `{ name: 'x', testDir: './y' ... }`. A project written another way is not seen, and its specs
#     fail as "not under the testDir of any Playwright project" (a false fail, never a false pass).
#   - The enabled-step reader assumes the layout GitHub uses here: `jobs:` at column 0, jobs at two
#     spaces, `steps:` at four, steps at six. It does not evaluate expressions other than a literal
#     `if: false` / `if: ${{ false }}`, nor `continue-on-error`.
#
# REGISTRATION_ROOT points the check at another copy of the repository (used to prove it
# goes red against a copy with an unregistered file); it defaults to this repository.
set -uo pipefail
ROOT="${REGISTRATION_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
cd "$ROOT"
CI=.github/workflows/portico-tests.yml
failures=()
fail() { failures+=("$1"); }

# Candidate files come from git, never from walking the filesystem: tracked files plus untracked
# files that are NOT ignored. Ignored paths (agent worktrees under .claude/worktrees, node_modules,
# bin/ obj/, graphify-out, ...) are therefore never considered, so a stray file in one of them
# cannot fail the guard, while a tracked or untracked-but-not-ignored stray file still does.
# A path that is tracked but deleted from the working tree is skipped.
if ! git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
  echo "REGISTRATION FAILED: $ROOT is not a git work tree; the guard enumerates files with git ls-files" >&2
  exit 1
fi
candidates="$(git -c core.quotepath=off ls-files --cached --others --exclude-standard | sort -u \
  | while IFS= read -r f; do [[ -e "$f" ]] && printf '%s\n' "$f"; done)"

# ---- the CI workflow, enabled steps only ----------------------------------------------------
# Emits every non-comment line of every job and step that is not switched off with a literal
# `if: false`. Everything below that looks something up in CI looks it up in this text.
ci_enabled() {
  awk '
    function flush_step() { if (inst && !soff) jb = jb sb; sb = ""; soff = 0 }
    function flush_job()  { flush_step(); if (!joff) printf "%s", jb; jb = ""; joff = 0; inst = 0 }
    { line = $0 }
    line ~ /^[[:space:]]*#/ { next }
    { sub(/[[:space:]]+#.*$/, "", line) }
    line ~ /^[A-Za-z]/ { flush_job(); injobs = (line ~ /^jobs:/); next }
    !injobs { next }
    line ~ /^  [A-Za-z0-9_-]+:[[:space:]]*$/ { flush_job(); next }
    line ~ /^    steps:[[:space:]]*$/ { inst = 1; next }
    inst && line ~ /^      - / { flush_step() }
    line ~ /if:[[:space:]]*(false|\$\{\{[[:space:]]*false[[:space:]]*\}\})[[:space:]]*$/ {
      if (line ~ /^    if:/) joff = 1; else if (inst) soff = 1
    }
    { if (inst) sb = sb line "\n"; else jb = jb line "\n" }
    END { flush_job() }
  ' "$CI"
}
ci_text="$(ci_enabled)"
[[ -n "$ci_text" ]] || fail "no enabled job or step could be read from $CI"

# ---- db/tests ---------------------------------------------------------------------------
# SUITES entries from setup.sh: name|file|expected|extra, one quoted line each inside SUITES=( ... ).
suite_entries="$(awk '/^SUITES=\(/{f=1;next} f&&/^\)/{f=0} f' setup.sh \
  | sed -n 's/^[[:space:]]*"\(.*\)"[[:space:]]*$/\1/p')"
suite_files="$(awk -F'|' '{print $2}' <<< "$suite_entries")"
# CI: lines that START with run_suite (after indentation): `run_suite <name> <file> <count> ...`.
ci_lines="$(grep -E '^[[:space:]]+run_suite[[:space:]]' <<< "$ci_text")"
ci_files="$(awk '{print $3}' <<< "$ci_lines")"
# status.sh: lines that START with run_suite: `run_suite "<label>" <path> <count> ...`.
status_lines="$(grep -E '^[[:space:]]*run_suite[[:space:]]+"' bin/status.sh)"
[[ -n "$suite_entries" ]] || fail "no SUITES entries could be read from setup.sh"
[[ -n "$ci_lines" ]]      || fail "no enabled run_suite lines could be read from $CI"
[[ -n "$status_lines" ]]  || fail "no run_suite lines could be read from bin/status.sh"

n_suites=0
while IFS= read -r path; do
  [[ -z "$path" ]] && continue
  base="$(basename "$path")"
  if [[ "$base" != *_test.sql ]]; then
    fail "db/tests/$base is a .sql file that is not named *_test.sql, so it can never be a suite"
    continue
  fi
  n_suites=$((n_suites + 1))
  grep -qxF -- "$base" <<< "$suite_files" || fail "db/tests/$base is not in SUITES in setup.sh"
  grep -qxF -- "$base" <<< "$ci_files"    || fail "db/tests/$base has no enabled run_suite line in $CI"
  grep -qF  -- " db/tests/$base " <<< "$status_lines" || fail "db/tests/$base has no run_suite line in bin/status.sh"
  # Expected pass count must be the same number in all three places.
  c_setup="$(awk -F'|' -v f="$base" '$2 == f {print $3; exit}' <<< "$suite_entries")"
  c_ci="$(awk -v f="$base" '$3 == f {print $4; exit}' <<< "$ci_lines")"
  c_status="$(sed -nE "s#^[[:space:]]*run_suite[[:space:]]+\"[^\"]*\"[[:space:]]+db/tests/${base//./\\.}[[:space:]]+([^[:space:]]+).*#\\1#p" <<< "$status_lines" | head -1)"
  if [[ -n "$c_setup" && -n "$c_ci" && -n "$c_status" ]]; then
    if [[ ! "$c_setup" =~ ^[0-9]+$ || "$c_setup" -eq 0 ]]; then
      fail "db/tests/$base: expected pass count in setup.sh is '$c_setup', not a positive number"
    elif [[ "$c_setup" != "$c_ci" || "$c_setup" != "$c_status" ]]; then
      fail "db/tests/$base: expected pass count differs: setup.sh=$c_setup, CI=$c_ci, bin/status.sh=$c_status"
    fi
  fi
done < <(grep -E '^db/tests/[^/]+\.sql$' <<< "$candidates")
[[ $n_suites -gt 0 ]] || fail "no db/tests/*_test.sql suite was found: an empty scan is a failure"

# A rollback check script must be run by an enabled CI step, not just exist.
while IFS= read -r rb; do
  [[ -z "$rb" ]] && continue
  awk -v b="$rb" '{ for (i = 1; i <= NF; i++) if ($i == b || $i == "../" b || $i == "./" b) f = 1 } END { exit !f }' <<< "$ci_text" \
    || fail "$rb is not run by any enabled step in $CI (a rollback nobody runs is not tested)"
done < <(grep -E '^db/tests/[^/]*rollback[^/]*\.sh$' <<< "$candidates")

# ---- manual proofs: red proofs that are NOT in the required gate -----------------------------
# A proof that takes many full gate runs (mutation-ledger-red.sh: nine) cannot be a required check. It is listed HERE so that it is a decision and not an
# omission: it must exist, a job of the workflow must run it (workflow_dispatch and the nightly schedule), and that job must not be one of the `gate` job's
# needs, so a red proof can never block a merge and a merge can never silently stop running it.
MANUAL_PROOFS=(db/tests/mutation-ledger-red.sh)
# needs: may be written inline (`needs: [a, b]`), as a scalar (`needs: a`) or as a block (`needs:` then `      - a` lines); all three are read.
gate_needs="$(awk '
  /^  gate:/ { g = 1; next }
  g && /^  [a-z]/ { g = 0 }
  g && /^    needs:/ { n = 1; sub(/^    needs:[ ]*/, ""); if (length($0) > 0) print; next }
  n && /^ +-[ ]/ { sub(/^ *-[ ]*/, ""); print; next }
  n && /^    [a-z]/ { n = 0 }
' "$CI")"
[[ -n "$gate_needs" ]] || fail "the gate job's needs: line could not be read from $CI"
for mp in "${MANUAL_PROOFS[@]}"; do
  [[ -f "$mp" ]] || { fail "$mp is listed as a manual proof but does not exist"; continue; }
  awk -v b="$mp" '{ for (i = 1; i <= NF; i++) if ($i == b) f = 1 } END { exit !f }' <<< "$ci_text" \
    || fail "$mp is a manual proof: a job in $CI must run it (workflow_dispatch and nightly), and none does"
done
grep -q 'ledger-red' <<< "$gate_needs" && fail "the ledger-red job is in the gate job's needs: a manual proof must not block a merge ($CI)"

# ---- tests/**: Playwright test files --------------------------------------------------------
# Projects: name -> testDir, from `{ name: 'x', testDir: './y' ... }` in the config (one line each).
projects="$(grep -oE "name: '[A-Za-z0-9_-]+', testDir: '\./[A-Za-z0-9_/-]+'" tests/playwright.config.ts \
  | sed -E "s/name: '([^']+)', testDir: '\.\/([^']+)'/\1 \2/")"
[[ -n "$projects" ]] || fail "no Playwright project could be read from tests/playwright.config.ts"
if grep -vE '^[[:space:]]*(//|\*|/\*)' tests/playwright.config.ts | grep -qE 'testMatch|testIgnore'; then
  fail "tests/playwright.config.ts sets testMatch or testIgnore, which this guard does not evaluate; remove it or extend the guard"
fi
ci_projects="$(grep -oE -- '--project=[A-Za-z0-9_-]+' <<< "$ci_text" | sed 's/--project=//' | sort -u)"
n_specs=0
while IFS= read -r spec; do
  [[ -z "$spec" ]] && continue
  n_specs=$((n_specs + 1))
  rel="${spec#tests/}"
  top="${rel%%/*}"
  proj="$(awk -v d="$top" '$2 == d {print $1}' <<< "$projects")"
  if [[ -z "$proj" ]]; then
    fail "tests/$rel is not under the testDir of any Playwright project in tests/playwright.config.ts"
  elif ! grep -qxF -- "$proj" <<< "$ci_projects"; then
    fail "tests/$rel belongs to Playwright project '$proj', which $CI never runs in an enabled step (--project=$proj)"
  fi
done < <(grep -E '^tests/.*\.(spec|test)\.[cm]?[jt]sx?$' <<< "$candidates" | grep -v '/node_modules/')
[[ $n_specs -gt 0 ]] || fail "no Playwright spec or test file was found under tests/: an empty scan is a failure"

# ---- .NET test projects in the solution -----------------------------------------------------
n_proj=0
while IFS= read -r proj; do
  [[ -z "$proj" ]] && continue
  n_proj=$((n_proj + 1))
  rel="${proj#./}"
  grep -qF -- "Path=\"$rel\"" Portico.slnx || fail "$rel is not in Portico.slnx, so 'dotnet test Portico.slnx' never runs it"
done < <(grep -E '(^|/)[^/]*Tests?\.csproj$' <<< "$candidates" | grep -Ev '(^|/)(node_modules|obj|bin)/')
[[ $n_proj -gt 0 ]] || fail "no *Tests.csproj / *Test.csproj was found: an empty scan is a failure"

if [[ ${#failures[@]} -gt 0 ]]; then
  echo "REGISTRATION FAILED:" >&2
  printf '  %s\n' "${failures[@]}" >&2
  exit 1
fi
echo "registration ok: every db suite, Playwright spec and .NET test project is wired into what CI runs"
