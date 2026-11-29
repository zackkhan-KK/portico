#!/usr/bin/env bash
# The totp-replay.1 evidence chain on the main-based branch: the review's mutants (C# and served e2e), then the whole dotnet suite forward and reverse.
# It is ONE heavy run: start it only through with-heavy-lock.sh (one heavy run at a time on this Mac), from the repository root of this branch.
#
#   artifacts/w4/totp-replay.1/scripts/with-heavy-lock.sh artifacts/w4/totp-replay.1/scripts/chain-main.sh
set -uo pipefail
cd "$(git rev-parse --show-toplevel)" || exit 2
D=artifacts/w4/totp-replay.1; E=$D/final; S=$D/scripts
mkdir -p "$E"
"$S/mutants.sh" "$E/mutants" > "$E/mutants.stdout" 2>&1; echo "mutants exit=$?"
"$S/dotnet-run.sh" "$E/dotnet-forward.log" > /dev/null 2>&1; echo "forward exit=$?"
PORTICO_TEST_CLASS_ORDER=reverse PORTICO_TEST_CLASS_ORDER_LOG="$PWD/$E/class-order-reverse.txt" "$S/dotnet-run.sh" "$E/dotnet-reverse.log" > /dev/null 2>&1; echo "reverse exit=$?"
