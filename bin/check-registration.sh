#!/usr/bin/env bash
# Registration guard. A test file that nothing runs is worse than no test: it reads as
# coverage. This fails (exit 1) when any of these is true:
#
#   db/tests    a *.sql that is not named *_test.sql, or a *_test.sql that is missing from the
#               SUITES list in setup.sh, from a `run_suite` line in the CI workflow, or from a
#               `run_suite` line in bin/status.sh. (Other file types, such as the gate's .sh
#               scripts, are not suites and are ignored.)
#   tests/      a *.spec.ts under a directory that is not the testDir of a Playwright project in
#               tests/playwright.config.ts, or whose project the CI workflow never runs
#               (--project=<name>).
#   .NET        a *.Tests.csproj that Portico.slnx does not list.
#
# Matching is by exact field or fixed string on the real registration lines (comments never
# count), never by a regex substring of the whole file.
#
# REGISTRATION_ROOT points the check at another copy of the repository (used to prove it
# goes red against a copy with an unregistered file); it defaults to this repository.
set -uo pipefail
ROOT="${REGISTRATION_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
cd "$ROOT"
CI=.github/workflows/portico-tests.yml
failures=()
fail() { failures+=("$1"); }

# ---- db/tests ---------------------------------------------------------------------------
# SUITES entries from setup.sh: the second field of each quoted line inside SUITES=( ... ).
suite_files="$(awk '/^SUITES=\(/{f=1;next} f&&/^\)/{f=0} f' setup.sh \
  | sed -n 's/^[[:space:]]*"\(.*\)"[[:space:]]*$/\1/p' | awk -F'|' '{print $2}')"
# CI: lines that START with run_suite (after indentation): `run_suite <name> <file> <count> ...`.
ci_files="$(grep -E '^[[:space:]]+run_suite[[:space:]]' "$CI" | awk '{print $3}')"
# status.sh: lines that START with run_suite: `run_suite "<label>" <path> <count> ...`.
status_lines="$(grep -E '^[[:space:]]*run_suite[[:space:]]+"' bin/status.sh)"

shopt -s nullglob
for path in db/tests/*.sql; do
  base="$(basename "$path")"
  if [[ "$base" != *_test.sql ]]; then
    fail "db/tests/$base is a .sql file that is not named *_test.sql, so it can never be a suite"
    continue
  fi
  grep -qxF -- "$base" <<< "$suite_files" || fail "db/tests/$base is not in SUITES in setup.sh"
  grep -qxF -- "$base" <<< "$ci_files"    || fail "db/tests/$base has no run_suite line in $CI"
  grep -qF  -- " db/tests/$base " <<< "$status_lines" || fail "db/tests/$base has no run_suite line in bin/status.sh"
done

# ---- tests/**/*.spec.ts -----------------------------------------------------------------
# Projects: name -> testDir, from `{ name: 'x', testDir: './y' ... }` in the config.
projects="$(grep -oE "name: '[A-Za-z0-9_-]+', testDir: '\./[A-Za-z0-9_/-]+'" tests/playwright.config.ts \
  | sed -E "s/name: '([^']+)', testDir: '\.\/([^']+)'/\1 \2/")"
ci_projects="$(grep -oE -- '--project=[A-Za-z0-9_-]+' "$CI" | sed 's/--project=//' | sort -u)"
while IFS= read -r spec; do
  rel="${spec#tests/}"
  top="${rel%%/*}"
  proj="$(awk -v d="$top" '$2 == d {print $1}' <<< "$projects")"
  if [[ -z "$proj" ]]; then
    fail "tests/$rel is not under the testDir of any Playwright project in tests/playwright.config.ts"
  elif ! grep -qxF -- "$proj" <<< "$ci_projects"; then
    fail "tests/$rel belongs to Playwright project '$proj', which $CI never runs (--project=$proj)"
  fi
done < <(find tests -name '*.spec.ts' -not -path '*/node_modules/*' | sort)

# ---- *.Tests.csproj in the solution -----------------------------------------------------
while IFS= read -r proj; do
  rel="${proj#./}"
  grep -qF -- "Path=\"$rel\"" Portico.slnx || fail "$rel is not in Portico.slnx, so 'dotnet test Portico.slnx' never runs it"
done < <(find . -name '*.Tests.csproj' -not -path '*/node_modules/*' -not -path '*/obj/*' -not -path '*/bin/*' | sort)

if [[ ${#failures[@]} -gt 0 ]]; then
  echo "REGISTRATION FAILED:" >&2
  printf '  %s\n' "${failures[@]}" >&2
  exit 1
fi
echo "registration ok: every db suite, Playwright spec and .NET test project is wired into what CI runs"
