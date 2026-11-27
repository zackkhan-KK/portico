#!/usr/bin/env bash
# Every log of the rehearsal at ONE sha, in order, from committed scripts. Run it from a clean checkout of the branch (the runner archives HEAD and refuses nothing else).
#   artifacts/w6/ci-rehearsal/scripts/run-all.sh [pg port for the flake probes, default 55481]   (the flake probes need a THROWAWAY Postgres you started: PGHOST PGPORT PGUSER PGPASSWORD)
# Steps: required jobs (warm, 2 vCPU / 7 GB) + nightly ledger-red; one COLD app job; the hosts red/green; the negative controls; the IPv6 evidence on w1.1e; the a11y flake before/after.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
[[ -z "$(git status --porcelain -- . ':!artifacts/w6/ci-rehearsal' ':!docs/CI-REHEARSAL.md')" ]] || { echo "commit first: the logs must describe a sha" >&2; exit 2; }
A=artifacts/w6/ci-rehearsal; I="${CI_REHEARSAL_IMAGE:-portico-ci-base:w6-sdk300}"; rc=0
step() { echo "=== $*"; }
rm -rf "$A/cold" "$A/hosts" "$A/negative-controls" "$A/w1.1e-evidence" "$A/a11y-flake" 2>/dev/null
for f in harness dotnet postgres16 app mutation gate ledger-red; do rm -f "$A/$f.txt"; done
step required jobs;  node bin/ci-rehearsal.mjs --image "$I" --cpus 2 --memory 7g --logs "$A" || rc=1
step nightly;        node bin/ci-rehearsal.mjs --image "$I" --cpus 2 --memory 7g --event schedule --jobs ledger-red --logs "$A" || rc=1
step cold app job;   node bin/ci-rehearsal.mjs --image "$I" --cpus 2 --memory 7g --cold --jobs app --logs "$A/cold" || rc=1
step hosts;          "$A/scripts/hosts-proof.sh" "$A/hosts" "$I" || rc=1
step negative;       "$A/scripts/negative-controls.sh" "$A/negative-controls" "$I" || rc=1
step ipv6-w1.1e;     "$A/scripts/ipv6-proof.sh" "$A/w1.1e-evidence" w1.1e "$I" || rc=1
if [[ -n "${PGHOST:-}" ]]; then
  F="$A/a11y-flake"; mkdir -p "$F"; SPEC="e2e/a11y-sweep.spec.ts"; G='form commercial_registration'
  FIX="$(git log --format=%H --grep='^a11y-sweep flake: the surfaces fixture' -1)"; [[ -n "$FIX" ]] || { echo "the fixture-fix commit was not found on this branch" >&2; exit 3; }
  PRE="$(git rev-parse "$FIX^")"   # the tree before the surfaces fixture fix (on this branch)
  step flake before; FLAKE_REF="$PRE" PORT=7481 LOG="$F/before-fresh-load48.txt" bin/cpu-load.sh 48 bin/flake-probe.sh --fresh 10 "$SPEC" -g "$G" > /dev/null || rc=1
  step flake after;  PORT=7482 LOG="$F/after-repeat20.txt" bin/flake-probe.sh --repeat 20 "$SPEC" -g "$G" > /dev/null || rc=1
                     PORT=7483 LOG="$F/after-fresh20.txt" bin/flake-probe.sh --fresh 20 "$SPEC" -g "$G" > /dev/null || rc=1
                     PORT=7484 LOG="$F/after-fresh-load48.txt" bin/cpu-load.sh 48 bin/flake-probe.sh --fresh 10 "$SPEC" -g "$G" > /dev/null || rc=1
else echo "PGHOST not set: the flake probes were skipped"; fi
step table;          node "$A/scripts/results-table.mjs" "$A" --cold-dir "$A/cold" --update-doc docs/CI-REHEARSAL.md || rc=1
echo "run-all: exit $rc"; exit $rc
