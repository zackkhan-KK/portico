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
#      kind dotnet: build, then  dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~PasswordReset"  (a build that fails is INVALID);
#      kind check:  db/tests/rollback_014_check.sh on a fresh database (the mutant is in 014 or in 014_down);
#   4. the mutant is KILLED only if the run failed AND its output contains the TEXT named in the table ("FAIL [C6]": that assertion of the suite;
#      a test name: that HTTP test is among the failures). A run that fails for any other reason does not count as a kill;
#   5. `git apply -R` restores the tree. At the end the tree must equal HEAD again, or the script says so and fails.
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
      if printf '%s\n' "$failed" | grep -qF -- "$killer"; then result="KILLED ($count failed)"; else result="SURVIVED (named killer did not fail; $count failed)"; status=1; fi
      echo "$name | $result | $kind | $killer" | tee -a "$log"
    fi
  fi
  git apply -R "$dir/$patch"
done < "$dir/mutants.tsv"

if ! git diff --quiet HEAD -- src tests db; then echo "THE WORKING TREE WAS NOT RESTORED" | tee -a "$log"; status=1; fi
echo "# $n mutants run" >> "$log"
exit $status
