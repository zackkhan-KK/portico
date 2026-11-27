#!/usr/bin/env bash
# Every log of the rehearsal, in order, from committed scripts. Run it from a clean checkout of the branch (the runner archives HEAD and refuses nothing else).
#   artifacts/w6/ci-rehearsal/scripts/run-all.sh [PGHOST PGPORT PGUSER PGPASSWORD in the environment: a THROWAWAY Postgres YOU started and marked, for the flake probes]
#   ONLY=flake,table run-all.sh     run only the named parts (jobs, cold, hosts, negative, ipv6, flake, table); the default is all of them. A log is stamped with the sha it ran at.
# Parts: the required jobs (warm, 2 vCPU / 7 GB) and the nightly ledger-red; one COLD app job; the hosts red/green; the negative controls; the IPv6 evidence on w1.1e; the a11y flake before/after; the table.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
[[ -z "$(git status --porcelain -- . ':!artifacts/w6/ci-rehearsal' ':!docs/CI-REHEARSAL.md')" ]] || { echo "commit first: the logs must describe a sha" >&2; exit 2; }
A=artifacts/w6/ci-rehearsal; I="${CI_REHEARSAL_IMAGE:-portico-ci-base:w6-sdk300}"; rc=0
step() { echo "=== $*"; }
want() { [[ -z "${ONLY:-}" || ",$ONLY," == *",$1,"* ]]; }
if want jobs; then
  for f in harness dotnet postgres16 app mutation gate ledger-red; do rm -f "$A/$f.txt"; done
  step required jobs;  node bin/ci-rehearsal.mjs --image "$I" --cpus 2 --memory 7g --logs "$A" || rc=1
  step nightly;        node bin/ci-rehearsal.mjs --image "$I" --cpus 2 --memory 7g --event schedule --jobs ledger-red --logs "$A" || rc=1
fi
if want cold;     then rm -rf "$A/cold";             step cold app job; node bin/ci-rehearsal.mjs --image "$I" --cpus 2 --memory 7g --cold --jobs app --logs "$A/cold" || rc=1; fi
if want hosts;    then rm -rf "$A/hosts";            step hosts;        "$A/scripts/hosts-proof.sh" "$A/hosts" "$I" || rc=1; fi
if want negative; then rm -rf "$A/negative-controls"; step negative;   "$A/scripts/negative-controls.sh" "$A/negative-controls" "$I" || rc=1; fi
if want ipv6;     then rm -rf "$A/w1.1e-evidence";   step ipv6-w1.1e;   "$A/scripts/ipv6-proof.sh" "$A/w1.1e-evidence" w1.1e "$I" || rc=1; fi
if want flake; then
  if [[ -n "${PGHOST:-}" ]]; then
    rm -rf "$A/a11y-flake"; F="$PWD/$A/a11y-flake"; mkdir -p "$F"; SPEC="e2e/a11y-sweep.spec.ts"; G='form commercial_registration'     # ABSOLUTE: the probe changes directory
    FIX="$(git log --format=%H --grep='^a11y-sweep flake: the surfaces fixture' -1)"; [[ -n "$FIX" ]] || { echo "the fixture-fix commit was not found on this branch" >&2; exit 3; }
    PRE="$(git rev-parse "$FIX^")"   # the tree before the surfaces fixture fix (on this branch)
    step flake before; FLAKE_REF="$PRE" PORT=7481 LOG="$F/before-fresh-load48.txt" bin/cpu-load.sh 48 bin/flake-probe.sh --fresh 10 "$SPEC" -g "$G" > /dev/null || rc=1
    step flake after;  PORT=7482 LOG="$F/after-repeat20.txt" bin/flake-probe.sh --repeat 20 "$SPEC" -g "$G" > /dev/null || rc=1
                       PORT=7483 LOG="$F/after-fresh20.txt" bin/flake-probe.sh --fresh 20 "$SPEC" -g "$G" > /dev/null || rc=1
                       PORT=7484 LOG="$F/after-fresh-load48.txt" bin/cpu-load.sh 48 bin/flake-probe.sh --fresh 10 "$SPEC" -g "$G" > /dev/null || rc=1
    for f in before-fresh-load48 after-repeat20 after-fresh20 after-fresh-load48; do [[ -s "$F/$f.txt" ]] || { echo "MISSING LOG $f"; rc=1; }; done
  else echo "PGHOST not set: the flake probes were skipped"; rc=1; fi
fi
if want table; then step table; node "$A/scripts/results-table.mjs" "$A" --cold-dir "$A/cold" --update-doc docs/CI-REHEARSAL.md || rc=1; fi
echo "run-all: exit $rc"; exit $rc
