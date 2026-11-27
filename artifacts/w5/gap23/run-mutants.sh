#!/usr/bin/env bash
# Runs every W5.1 gap 23 mutant over HEAD, one at a time, and writes artifacts/w5/gap23/mutants.log (first line: the full `git rev-parse HEAD`).
#
#   [MUTANT_RUNS=N] [MUTANT_LOG=path] artifacts/w5/gap23/run-mutants.sh [<mutant name> ...]      (no names: all of them)
#
# For each row of mutants/mutants.tsv:
#   1. the patch file's sha256 must equal the one in the table (a patch edited after review is refused);
#   2. `git apply` the patch to src/ (it applies to the HEAD the patches were made against: the log's first line);
#   3. build, then run the cap tests:  dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~ProcessIdentityTests|FullyQualifiedName~StaffExportsTests|FullyQualifiedName~ExportRefusalMappingTests|FullyQualifiedName~ExportStoreTests"
#   4. the mutant is KILLED only if the test NAMED in the table is among the failures (any other failure does not count);
#   5. `git apply -R` restores the tree. At the end the tree must equal HEAD again, or the script says so and fails.
# Refuses to start unless src/, tests/ and db/ equal HEAD. Needs no file outside the repository. Run it OUTSIDE a restrictive sandbox
# (real Kestrel and the Docker socket; see README.md). Exit status 0 only when every mutant was killed by its named test.
set -u
cd "$(git rev-parse --show-toplevel)"
dir=artifacts/w5/gap23/mutants
log="${MUTANT_LOG:-artifacts/w5/gap23/mutants.log}"
runs="${MUTANT_RUNS:-1}"   # MUTANT_RUNS=5 repeats every selected mutant 5 times: a race-dependent mutant must be killed EVERY time
want=("$@")

if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD." >&2
  exit 3
fi

{ git rev-parse HEAD
  echo "# each mutant over this HEAD, the cap tests only: dotnet test tests/Portico.Api.Tests --filter FullyQualifiedName~ProcessIdentityTests|FullyQualifiedName~StaffExportsTests|FullyQualifiedName~ExportRefusalMappingTests|FullyQualifiedName~ExportStoreTests"
  echo "# columns: mutant | result | tests that failed (count) | the named killer"; } > "$log"

status=0
while IFS=$'\t' read -r name patch killer sha; do
  case "$name" in ''|'#'*) continue ;; esac
  if [ ${#want[@]} -gt 0 ] && [[ ! " ${want[*]} " == *" $name "* ]]; then continue; fi

  for ((run = 1; run <= runs; run++)); do
  actual=$(shasum -a 256 "$dir/$patch" | cut -d' ' -f1)
  if [ "$actual" != "$sha" ]; then echo "$name | PATCH SHA256 MISMATCH" | tee -a "$log"; status=1; break; fi
  if ! git apply "$dir/$patch"; then echo "$name | DOES NOT APPLY TO THIS HEAD" | tee -a "$log"; status=1; break; fi

  if ! dotnet build tests/Portico.Api.Tests -v q > /dev/null 2>&1; then
    echo "$name | BUILD FAILED (the mutant is not valid C#)" | tee -a "$log"; status=1
    git apply -R "$dir/$patch"; break
  fi
  out=$(dotnet test tests/Portico.Api.Tests --no-build --filter "FullyQualifiedName~ProcessIdentityTests|FullyQualifiedName~StaffExportsTests|FullyQualifiedName~ExportRefusalMappingTests|FullyQualifiedName~ExportStoreTests" --blame-hang-timeout 120s 2>&1)
  git apply -R "$dir/$patch"

  failed=$(printf '%s\n' "$out" | grep -E '^  Failed ' | sed -E 's/^  Failed Portico\.Api\.Tests\.//; s/ \[.*//')
  count=$(printf '%s\n' "$failed" | grep -c . || true)
  if printf '%s\n' "$failed" | grep -qF "$killer"; then result=KILLED; else result="SURVIVED (named killer did not fail)"; status=1; fi
  echo "$name | $result | $count failed | $killer | run $run of $runs" | tee -a "$log"
  done
done < "$dir/mutants.tsv"

if ! git diff --quiet HEAD -- src tests db; then echo "THE WORKING TREE WAS NOT RESTORED" | tee -a "$log"; status=1; fi
exit $status
