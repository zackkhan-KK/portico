#!/usr/bin/env bash
# Runs every W1.3 mutant over HEAD, one at a time, and writes artifacts/w1/w1.3/mutants.log (first line: the full `git rev-parse HEAD`).
#
#   [MUTANT_LOG=path] artifacts/w1/w1.3/run-mutants.sh [<mutant name> ...]      (no names: all of them)
#
# For each row of mutants/mutants.tsv:
#   1. the patch file's sha256 must equal the one in the table (a patch edited after review is refused);
#   2. `git apply` the patch (it applies to the HEAD the patches were made against: the log's first line);
#   3. kind sql:    a FRESH database on the cluster named by the PG* variables, every migration in order, then db/tests/password_reset_014_test.sql
#                   (a migration that no longer applies is reported INVALID and fails the run);
#      kind dotnet: build, then  dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~PasswordReset"  (a build that fails is INVALID; so is a test run that
#                   prints no verdict, i.e. no summary line with a Total above zero: the output tail is then kept in the log);
#      kind check:  db/tests/rollback_014_check.sh on a fresh database (the mutant is in 014 or in 014_down);
#   4. the mutant is KILLED only if the run failed AND its output contains the TEXT named in the table ("FAIL [C6]": that assertion of the suite;
#      a test name: that HTTP test is among the failures). A run that fails for any other reason does not count as a kill;
#   5. `git apply -R` restores the tree. If it fails the script logs "<name> | NOT RESTORED", sets the status to 1 and STOPS (the next mutant would be judged against
#      the previous one). At the end the tree must equal HEAD again, or the script says so and fails.
# Refuses to start unless src/, tests/ and db/ equal HEAD. Run it OUTSIDE a restrictive sandbox (a Postgres cluster you own, the Docker socket for
# Testcontainers). Exit status 0 only when every mutant was killed by its named assertion or test.
set -u
cd "$(git rev-parse --show-toplevel)"
dir=artifacts/w1/w1.3/mutants
log="${MUTANT_LOG:-artifacts/w1/w1.3/mutants.log}"
filter='FullyQualifiedName~PasswordReset'   # PasswordResetTests and PasswordResetRaceTests
want=("$@")

if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD." >&2
  exit 3
fi

{ git rev-parse HEAD
  echo "# each mutant over this HEAD. sql: a fresh database, every migration, db/tests/password_reset_014_test.sql. dotnet: dotnet test tests/Portico.Api.Tests --filter '$filter'"
  echo "# columns: mutant | result | kind | the text that must appear in the failure"; } > "$log"

status=0
n=0
while IFS=$'\t' read -r name kind patch killer sha; do
  case "$name" in ''|'#'*) continue ;; esac
  if [ ${#want[@]} -gt 0 ] && [[ ! " ${want[*]} " == *" $name "* ]]; then continue; fi
  n=$((n + 1))

  actual=$(shasum -a 256 "$dir/$patch" | cut -d' ' -f1)
  if [ "$actual" != "$sha" ]; then echo "$name | PATCH SHA256 MISMATCH | $kind" | tee -a "$log"; status=1; continue; fi
  if ! git apply "$dir/$patch"; then echo "$name | DOES NOT APPLY TO THIS HEAD | $kind" | tee -a "$log"; status=1; continue; fi

  if [ "$kind" = sql ]; then
    db="w13_mut_$$_$n"
    psql -X -q -c "create database $db" postgres > /dev/null
    applied=1
    for f in db/migrations/*.sql; do
      if ! PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$db" -f "$f" > /dev/null 2>&1; then applied=0; break; fi
    done
    if [ $applied -eq 0 ]; then
      echo "$name | INVALID (a migration does not apply to the mutant) | $kind | $killer" | tee -a "$log"; status=1
    else
      out=$(psql -X -v ON_ERROR_STOP=1 -d "$db" -f db/tests/password_reset_014_test.sql 2>&1); rc=$?
      if [ $rc -ne 0 ] && printf '%s\n' "$out" | grep -qF -- "$killer"; then result=KILLED
      elif [ $rc -ne 0 ]; then result="SURVIVED (the suite failed, but not on the named assertion: $(printf '%s\n' "$out" | grep -m1 -E 'FAIL|ERROR' | cut -c1-160))"; status=1
      else result="SURVIVED (the suite is green)"; status=1; fi
      echo "$name | $result | $kind | $killer" | tee -a "$log"
    fi
    psql -X -q -c "drop database if exists $db" postgres > /dev/null
  elif [ "$kind" = check ]; then
    db="w13_chk_$$_$n"
    psql -X -q -c "create database $db" postgres > /dev/null
    out=$(bash db/tests/rollback_014_check.sh "$db" 2>&1); rc=$?
    if [ $rc -ne 0 ] && printf '%s\n' "$out" | grep -qF -- "$killer"; then result=KILLED
    elif [ $rc -ne 0 ]; then result="SURVIVED (the check failed, but not on the named message: $(printf '%s\n' "$out" | grep -m1 'ROLLBACK 014 CHECK FAILED' | cut -c1-200))"; status=1
    else result="SURVIVED (the rollback check is green)"; status=1; fi
    echo "$name | $result | $kind | $killer" | tee -a "$log"
    psql -X -q -c "drop database if exists $db" postgres > /dev/null
  else
    if ! dotnet build tests/Portico.Api.Tests -v q > /dev/null 2>&1; then
      echo "$name | INVALID (the mutant is not valid C#) | $kind | $killer" | tee -a "$log"; status=1
    else
      out=$(dotnet test tests/Portico.Api.Tests --no-build --filter "$filter" --blame-hang-timeout 120s 2>&1)
      failed=$(printf '%s\n' "$out" | grep -E '^  Failed ' | sed -E 's/^  Failed Portico\.Api\.Tests\.//; s/ \[.*//')
      count=$(printf '%s\n' "$failed" | grep -c . || true)
      # A VERDICT is the summary line dotnet test prints when tests ran ("Passed!  - Failed: 0, Passed: 54 ... Total: 54", or "Failed!  - ..."), with Total above zero.
      # A run with no verdict (the test host crashed or hung, Testcontainers did not start, the filter matched nothing) proved nothing either way: it is INVALID, never
      # "survived" and never "killed", and it fails the run until somebody explains it. Its output tail goes into the log.
      verdict=$(printf '%s\n' "$out" | grep -E '^(Passed|Failed)! +- +Failed: +[0-9]+, Passed: +[0-9]+, Skipped: +[0-9]+, Total: +[1-9][0-9]*' | tail -1)
      if [ -z "$verdict" ]; then
        result="INVALID (no test verdict: dotnet test printed no summary with a Total above zero)"; status=1
      elif printf '%s\n' "$failed" | grep -qF -- "$killer"; then result="KILLED ($count failed; $(printf '%s' "$verdict" | sed -E 's/^[A-Za-z]+! +- +//'))"
      else result="SURVIVED (named killer did not fail; $count failed; $(printf '%s' "$verdict" | sed -E 's/^[A-Za-z]+! +- +//'))"; status=1; fi
      echo "$name | $result | $kind | $killer" | tee -a "$log"
      case "$result" in KILLED*) ;; *) { echo "#   output tail of $name:"; printf '%s\n' "$out" | tail -40 | sed 's/^/#   /'; } >> "$log" ;; esac
    fi
  fi
  # The tree must be back to HEAD before the next mutant: a patch that cannot be reversed leaves the previous mutant in the tree, and every result after it would be
  # judged against that. Stop at once, say which one, and fail.
  if ! git apply -R "$dir/$patch"; then
    echo "$name | NOT RESTORED | $kind" | tee -a "$log"
    status=1
    break
  fi
done < "$dir/mutants.tsv"

if ! git diff --quiet HEAD -- src tests db; then echo "THE WORKING TREE WAS NOT RESTORED" | tee -a "$log"; status=1; fi
echo "# $n mutants run" >> "$log"
# The split by kind, counted from the results above (never typed by hand): how many of each kind ran and how many were KILLED.
awk -F' \\| ' '/^#/ || NF < 3 {next} { split($2, r, " "); run[$3]++; if (r[1] == "KILLED") killed[$3]++ }
  END { printf "# by kind:"; for (i = 1; i <= 3; i++) { k = (i == 1 ? "sql" : i == 2 ? "dotnet" : "check"); printf "%s %s %d run, %d killed", (i > 1 ? ";" : ""), k, run[k], killed[k] } printf "\n" }' "$log" >> "$log"
exit $status
