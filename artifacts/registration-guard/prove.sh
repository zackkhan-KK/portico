#!/usr/bin/env bash
# Red-first proof for bin/check-registration.sh. For each rule it builds a temp copy of the repository
# (git archive of HEAD, then git init in a mktemp dir; the real repository is never touched), applies ONE
# defect, and runs both guards against it:
#   OLD  the guard at ${OLD_REF:-9684c6a}  (the filesystem-walking version; for the false-pass rules it
#        must report ok = the false pass this change closes)
#   NEW  bin/check-registration.sh in this checkout (must exit 1 with the named message)
# Cases tagged ignored/clean must make NEW exit 0. Output: one block per case, then a summary.
# Usage: artifacts/registration-guard/prove.sh [> artifacts/registration-guard/PROOF-rules.txt]
set -u
HERE="$(cd "$(dirname "$0")/../.." && pwd)"
OLD_REF="${OLD_REF:-9684c6a}"
T="$(mktemp -d "${TMPDIR:-/tmp}/regproof.XXXXXX")" || exit 99
cd "$HERE" || exit 99
git show "$OLD_REF:bin/check-registration.sh" > "$T/old.sh" || exit 99
cp bin/check-registration.sh "$T/new.sh"
mkdir "$T/repo"
git archive HEAD | tar -x -C "$T/repo"
G="git -C $T/repo"
$G init -q && $G add -A && $G -c user.email=t@t.t -c user.name=t commit -qm base
printf '%s\n' "# extra ignore rules for the proof" "tests/ignored-dir/" >> "$T/repo/.gitignore"
$G add .gitignore && $G -c user.email=t@t.t -c user.name=t commit -qm ignore

pass=0; bad=0
run_guard() { ( cd "$T/repo" && REGISTRATION_ROOT="$T/repo" bash "$1" 2>&1 ); }
reset() { $G reset -q --hard; $G clean -fdq; rm -rf "$T/repo/tests/ignored-dir" "$T/repo/.claude/worktrees"; }
sub() { perl -0pi -e "$2" "$T/repo/$1"; }   # sub <file> <perl s///>

# case <name> <expect-new: 1|0> <expect-old-passes: yes|no|-> <message-substring> -- (defect applied by the caller before)
finish() {
  local name=$1 want=$2 oldpass=$3 msg=$4 o n orc nrc ok=1
  o="$(run_guard "$T/old.sh")"; orc=$?
  n="$(run_guard "$T/new.sh")"; nrc=$?
  echo "=== $name"
  echo "  OLD ($OLD_REF) exit=$orc: $(head -3 <<< "$o" | tr '\n' '|' | cut -c1-230)"
  echo "  NEW exit=$nrc: $(head -4 <<< "$n" | tr '\n' '|' | cut -c1-330)"
  [[ $nrc -eq $want ]] || ok=0
  if [[ $want -eq 1 && -n "$msg" ]]; then grep -qF -- "$msg" <<< "$n" || ok=0; fi
  if [[ "$oldpass" == yes && $orc -ne 0 ]]; then ok=0; fi
  if [[ "$oldpass" == no && $orc -eq 0 ]]; then ok=0; fi
  if [[ $ok -eq 1 ]]; then echo "  => PASS (new guard exit $nrc as required${oldpass:+; old guard passes: $oldpass})"; pass=$((pass+1)); else echo "  => FAIL"; bad=$((bad+1)); fi
  reset
}

CI=.github/workflows/portico-tests.yml

echo "### baseline: clean copy"
finish "baseline clean copy" 0 yes ""

echo; echo "### ignored strays (the original bug): old guard fails, new guard passes"
mkdir -p "$T/repo/.claude/worktrees/agent-x/tests/Stray.Tests" "$T/repo/tests/ignored-dir/Foo.Tests"
: > "$T/repo/.claude/worktrees/agent-x/tests/Stray.Tests/Stray.Tests.csproj"
: > "$T/repo/tests/ignored-dir/Foo.Tests/Foo.Tests.csproj"; : > "$T/repo/tests/ignored-dir/stray.spec.ts"
finish "ignored stray csproj and spec" 0 no ""

echo; echo "### strays that are NOT ignored still fail (untracked, then tracked)"
mkdir -p "$T/repo/tests/untracked/Bar.Tests"; : > "$T/repo/tests/untracked/Bar.Tests/Bar.Tests.csproj"; : > "$T/repo/tests/untracked/orphan.spec.ts"; : > "$T/repo/db/tests/orphan.sql"
finish "untracked-not-ignored strays" 1 no "is not in Portico.slnx"
mkdir -p "$T/repo/tests/untracked/Bar.Tests"; : > "$T/repo/tests/untracked/Bar.Tests/Bar.Tests.csproj"; $G add -A
finish "tracked strays" 1 no "is not in Portico.slnx"

echo; echo "### rule: CI is read as enabled steps only (comments, if: false)"
sub $CI 's/^      - run: npx playwright test --project=authz --project=e2e/      # - run: npx playwright test --project=authz --project=e2e/m'
finish "CI step commented out (--project=authz/e2e only in a comment)" 1 yes "which $CI never runs in an enabled step"
sub $CI 's/^      - run: npx playwright test --project=authz --project=e2e/      - if: false\n        run: npx playwright test --project=authz --project=e2e/m'
finish "CI step disabled with if: false" 1 yes "which $CI never runs in an enabled step"
sub $CI 's/^  app:\n/  app:\n    if: false\n/m'
finish "CI job disabled with if: false" 1 yes "which $CI never runs in an enabled step"
sub $CI 's/^(          run_suite definer_008 .*)$/# $1/m'
finish "CI run_suite line commented out" 1 - "has no enabled run_suite line"

echo; echo "### rule: spec discovery covers .spec.tsx and .test.ts"
mkdir -p "$T/repo/tests/orphan"; : > "$T/repo/tests/orphan/z.spec.tsx"
finish "orphan .spec.tsx" 1 yes "tests/orphan/z.spec.tsx is not under the testDir"
mkdir -p "$T/repo/tests/orphan"; : > "$T/repo/tests/orphan/w.test.ts"
finish "orphan .test.ts" 1 yes "tests/orphan/w.test.ts is not under the testDir"

echo; echo "### rule: testMatch / testIgnore are refused (not evaluated)"
sub tests/playwright.config.ts "s/^  workers: 1,/  workers: 1,\n  testMatch: '**\/*.pw.ts',/m"
finish "testMatch in the Playwright config" 1 yes "sets testMatch or testIgnore"
sub tests/playwright.config.ts "s/^  workers: 1,/  workers: 1,\n  testIgnore: '**\/skip\/**',/m"
finish "testIgnore in the Playwright config" 1 yes "sets testMatch or testIgnore"

echo; echo "### rule: csproj discovery covers *.Test.csproj and *Tests.csproj"
mkdir -p "$T/repo/tests/Odd.Test"; : > "$T/repo/tests/Odd.Test/Odd.Test.csproj"
finish "unregistered *.Test.csproj" 1 yes "tests/Odd.Test/Odd.Test.csproj is not in Portico.slnx"
mkdir -p "$T/repo/tests/OddTests"; : > "$T/repo/tests/OddTests/OddTests.csproj"
finish "unregistered *Tests.csproj" 1 yes "tests/OddTests/OddTests.csproj is not in Portico.slnx"

echo; echo "### rule: zero found is a failure"
find "$T/repo/tests" -name '*.spec.ts' -not -path '*/node_modules/*' -delete
finish "zero Playwright specs" 1 yes "no Playwright spec or test file was found"
find "$T/repo" -name '*Tests.csproj' -delete
finish "zero test projects" 1 yes "no *Tests.csproj / *Test.csproj was found"
rm -f "$T/repo"/db/tests/*_test.sql
finish "zero db suites" 1 yes "no db/tests/*_test.sql suite was found"

echo; echo "### rule: expected pass count must agree across setup.sh, bin/status.sh and CI"
sub bin/status.sh 's/(staff_login_007_test\.sql )21 /${1}22 /'
finish "status.sh says 22, setup.sh and CI say 21" 1 yes "expected pass count differs: setup.sh=21, CI=21, bin/status.sh=22"
sub $CI 's/(run_suite security_003   security_003_test\.sql   )20/${1}19/'
finish "CI says 19, setup.sh and status.sh say 20" 1 yes "expected pass count differs: setup.sh=20, CI=19, bin/status.sh=20"
sub setup.sh 's/(hardening_005_test\.sql\|)12\|/${1}13|/'
finish "setup.sh says 13, CI and status.sh say 12" 1 yes "expected pass count differs: setup.sh=13, CI=12, bin/status.sh=12"

echo; echo "### rule: the CI rollback step is guarded"
sub $CI 's#\.\./db/tests/rollback_008_check\.sh portico_t_rollback_008#echo rollback check skipped#'
finish "rollback step replaced by an echo" 1 yes "db/tests/rollback_008_check.sh is not run by any enabled step"
sub $CI 's#^      - name: (Rollback of 008[^\n]*)#      - if: false\n        name: $1#m'
finish "rollback step disabled with if: false" 1 yes "db/tests/rollback_008_check.sh is not run by any enabled step"

echo; echo "SUMMARY: $pass cases as required, $bad not."
[[ $bad -eq 0 ]]
