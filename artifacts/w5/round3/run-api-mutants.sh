#!/usr/bin/env bash
# Runs every W5.1 round 3 API mutant over HEAD, one at a time. Called by run-evidence.sh (step api-mutants), whose log it fills.
#
#   artifacts/w5/round3/run-api-mutants.sh [<mutant name> ...]      (no names: all of them)
#
# For each row of api-mutants/mutants.tsv:
#   1. the patch's sha256 must equal the table's (a patch edited after review is refused);
#   2. `git apply` it; build; run the export API tests
#        dotnet test tests/Portico.Api.Tests --filter "FullyQualifiedName~StaffExportsTests|...~ExportStoreTests|...~ExportRefusalMappingTests"
#   3. the mutant is KILLED only if the test NAMED in the table is among the failures;
#   4. `git apply -R` restores the tree, and at the end the tree must equal HEAD again or the script says so and fails.
# Refuses to start unless src/, tests/ and db/ equal HEAD. Needs no file outside the repository. Exit 0 only when every mutant was killed by its named test.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
dir=artifacts/w5/round3/api-mutants
want=("$@")

if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD." >&2
  exit 3
fi

echo "# each mutant over this HEAD; the export API tests only"
status=0
while IFS=$'\t' read -r name patch killer sha; do
  case "$name" in ''|'#'*) continue ;; esac
  if [ ${#want[@]} -gt 0 ] && [[ ! " ${want[*]} " == *" $name "* ]]; then continue; fi

  actual=$(shasum -a 256 "$dir/$patch" | cut -d' ' -f1)
  if [ "$actual" != "$sha" ]; then echo "$name | PATCH SHA256 MISMATCH"; status=1; continue; fi
  if ! git apply "$dir/$patch"; then echo "$name | DOES NOT APPLY TO THIS HEAD"; status=1; continue; fi
  if ! dotnet build tests/Portico.Api.Tests -v q > /dev/null 2>&1; then
    echo "$name | BUILD FAILED (the mutant is not valid C#)"; status=1
    git apply -R "$dir/$patch"; continue
  fi
  out=$(dotnet test tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s \
        --filter "FullyQualifiedName~StaffExportsTests|FullyQualifiedName~ExportStoreTests|FullyQualifiedName~ExportRefusalMappingTests" 2>&1)
  git apply -R "$dir/$patch"

  failed=$(printf '%s\n' "$out" | grep -E '^  Failed ' | sed -E 's/^  Failed Portico\.Api\.Tests\.//; s/ \[.*//')
  count=$(printf '%s\n' "$failed" | grep -c . || true)
  if printf '%s\n' "$failed" | grep -qF "$killer"; then result=KILLED; else result="SURVIVED (named killer did not fail)"; status=1; fi
  echo "$name | $result | $count failed | $killer"
done < "$dir/mutants.tsv"

if ! git diff --quiet HEAD -- src tests db; then echo "THE WORKING TREE WAS NOT RESTORED"; status=1; fi
exit $status
