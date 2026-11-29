#!/usr/bin/env bash
# The totp-replay.1 evidence chain on the 010 branch: the review tests green on the integrated schema, the C# mutants, then the whole dotnet suite forward and
# reverse. It is ONE heavy run: start it only through with-heavy-lock.sh (one heavy run at a time on this Mac), from the repository root of this branch.
#
#   <main-based checkout>/artifacts/w4/totp-replay.1/scripts/with-heavy-lock.sh artifacts/w4/totp-replay-on-010/scripts/chain-1.sh
set -uo pipefail
cd "$(git rev-parse --show-toplevel)" || exit 2
D=artifacts/w4/totp-replay-on-010; E=$D/final-1; S=$D/scripts
mkdir -p "$E"
"$S/dotnet-run.sh" "$E/green-1-review-tests.log" 'FullyQualifiedName~StaffMfaStepReviewTests' > /dev/null 2>&1; echo "review tests exit=$?"
"$S/mutants-1.sh" "$E/mutants" > "$E/mutants.stdout" 2>&1; echo "mutants exit=$?"
"$S/dotnet-run.sh" "$E/dotnet-forward.log" > /dev/null 2>&1; echo "forward exit=$?"
PORTICO_TEST_ORDER=reverse "$S/dotnet-run.sh" "$E/dotnet-reverse.log" > /dev/null 2>&1; echo "reverse exit=$?"
