#!/usr/bin/env bash
# The dotnet job of ANOTHER branch (default w1.1e), on a container with the IPv6 loopback and on one without it. These logs are NOT part of this branch: every log says so (the runner's
# "NOT PART OF THIS BRANCH" line names the ref and sha it tested). W1.1e's real-Kestrel tests need ::1 and 127.0.0.1 as two different clients.
#   artifacts/w6/ci-rehearsal/scripts/ipv6-proof.sh <out dir> [ref, default w1.1e] [docker image]
set -u
cd "$(dirname "$0")/../../../.." || exit 1
OUT="${1:?out dir}"; REF="${2:-w1.1e}"; IMAGE="${3:-portico-ci-base:w6-sdk300}"
[[ -z "$(git status --porcelain -- bin .github)" ]] || { echo "commit first" >&2; exit 2; }
git rev-parse --verify "$REF^{commit}" > /dev/null || exit 64
mkdir -p "$OUT/with-ipv6" "$OUT/no-ipv6"
node bin/ci-rehearsal.mjs --image "$IMAGE" --ref "$REF" --jobs dotnet --logs "$OUT/with-ipv6"; a=$?
node bin/ci-rehearsal.mjs --image "$IMAGE" --ref "$REF" --jobs dotnet --no-ipv6 --logs "$OUT/no-ipv6"; b=$?
echo "with ::1: exit $a (wanted 0); without ::1: exit $b (wanted 1)"
grep -c "PRECONDITION: the IPv6 loopback" "$OUT/no-ipv6/dotnet.txt" | sed 's/^/tests that said PRECONDITION in the no-::1 log: /'
[[ $a -eq 0 && $b -eq 1 ]]
