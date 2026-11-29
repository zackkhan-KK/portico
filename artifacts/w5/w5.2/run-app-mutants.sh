#!/usr/bin/env bash
# Runs every W5.2 application mutant over HEAD, one at a time (the patches are in app-mutants/, table in app-mutants/mutants.tsv).
#
#   artifacts/w5/w5.2/run-app-mutants.sh [<mutant name> ...]      (no names: all of them)
#
# For each row: the patch's sha256 must equal the table's (a patch edited after review is refused); `git apply` it; build; run the export worker and CSV tests
#   dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~ExportWorkerTests|FullyQualifiedName~ExportCsvTests|FullyQualifiedName~ExportRetentionTests"
# The mutant is KILLED only if the test NAMED in the table is among the failures and dotnet printed a verdict (a run that printed none is INVALID); `git apply -R` restores the tree
# (if it fails the script prints "<name> | NOT RESTORED" and stops) and at the end the tree must equal HEAD again.
# Refuses to start unless src/, tests/, db/ and bin/ equal HEAD. Needs a docker daemon (the tests start their own PostgreSQL). Exit 0 only when every mutant was killed by its named test.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../../.."
git rev-parse HEAD
dir=artifacts/w5/w5.2/app-mutants
want=("$@")

if ! git diff --quiet HEAD -- src tests db bin || [ -n "$(git ls-files --others --exclude-standard -- src tests db bin)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD." >&2
  exit 3
fi

echo "# each mutant over this HEAD; the export worker, CSV and retention tests only"
status=0
while IFS=$'\t' read -r name patch killer sha; do
  case "$name" in ''|'#'*) continue ;; esac
  if [ ${#want[@]} -gt 0 ] && [[ ! " ${want[*]} " == *" $name "* ]]; then continue; fi

  actual=$(shasum -a 256 "$dir/$patch" | cut -d' ' -f1)
  if [ "$actual" != "$sha" ]; then echo "$name | PATCH SHA256 MISMATCH"; status=1; continue; fi
  if ! git apply "$dir/$patch"; then echo "$name | DOES NOT APPLY TO THIS HEAD"; status=1; continue; fi
  if ! dotnet build tests/Portico.Api.Tests -v q > /dev/null 2>&1; then
    echo "$name | BUILD FAILED (the mutant is not valid C#)"; status=1
    if ! git apply -R "$dir/$patch"; then echo "$name | NOT RESTORED"; break; fi
    continue
  fi
  out=$(dotnet test tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s \
        --filter "FullyQualifiedName~ExportWorkerTests|FullyQualifiedName~ExportCsvTests|FullyQualifiedName~ExportRetentionTests" 2>&1)
  # The tree must be back to HEAD before the next mutant: a patch that cannot be reversed leaves this mutant in the tree and every later result would be judged against it.
  if ! git apply -R "$dir/$patch"; then echo "$name | NOT RESTORED"; status=1; break; fi

  failed=$(printf '%s\n' "$out" | grep -E '^  Failed ' | sed -E 's/^  Failed Portico\.Api\.Tests\.//; s/ \[.*//')
  count=$(printf '%s\n' "$failed" | grep -c . || true)
  # A VERDICT is dotnet's summary line ("Passed!  - Failed: 0, Passed: 42 ... Total: 42", or "Failed!  - ...") with a Total above zero. A run without one (the test host crashed or hung,
  # Testcontainers did not start, the filter matched nothing) proved nothing either way: it is INVALID, never "survived" and never "killed", and it fails the run until it is explained.
  verdict=$(printf '%s\n' "$out" | grep -E '^(Passed|Failed)! +- +Failed: +[0-9]+, Passed: +[0-9]+, Skipped: +[0-9]+, Total: +[1-9][0-9]*' | tail -1)
  if [ -z "$verdict" ]; then result="INVALID (no test verdict: dotnet test printed no summary with a Total above zero)"; status=1
  elif printf '%s\n' "$failed" | grep -qF "$killer"; then result=KILLED
  else result="SURVIVED (named killer did not fail)"; status=1; fi
  echo "$name | $result | $count failed | $killer"
  case "$result" in KILLED) ;; *) echo "#   output tail of $name:"; printf '%s\n' "$out" | tail -40 | sed 's/^/#   /' ;; esac
done < "$dir/mutants.tsv"

if ! git diff --quiet HEAD -- src tests db bin; then echo "THE WORKING TREE WAS NOT RESTORED"; status=1; fi
dotnet build tests/Portico.Api.Tests -v q > /dev/null 2>&1
exit $status
