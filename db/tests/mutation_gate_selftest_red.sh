#!/usr/bin/env bash
# Red proof for mutation_gate_selftest.sh: the self-test must pass on the real gate and FAIL on two doctored copies of norm_line.
#   usage: db/tests/mutation_gate_selftest_red.sh        (stdout is the evidence)
set -u
cd "$(dirname "$0")"
D="$(mktemp -d "${TMPDIR:-/tmp}/selftest-red.XXXXXX")" || exit 99
echo "### real gate"; ./mutation_gate_selftest.sh; echo "exit=$?"; echo
echo "### doctored: norm_line also normalises digits (a count difference would be 'confirmed')"
sed 's/^norm_line() {.*/norm_line() { sed -E "s\/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\/<uuid>\/g; s\/[0-9]+\/N\/g" <<< "$1"; }/' mutation_gate.sh > "$D/digits.sh"
MUTATION_GATE="$D/digits.sh" ./mutation_gate_selftest.sh; echo "exit=$?"; echo
echo "### doctored: norm_line normalises nothing (a uuid-only difference would be 'not confirmed')"
sed 's/^norm_line() {.*/norm_line() { printf "%s" "$1"; }/' mutation_gate.sh > "$D/none.sh"
MUTATION_GATE="$D/none.sh" ./mutation_gate_selftest.sh; echo "exit=$?"
