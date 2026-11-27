#!/usr/bin/env bash
# Runs proof steps against one of the three source trees the deployment is proved on. Each tree is `git archive <ref>` plus this checkout's deploy/ (make-tree.sh),
# and every log names its tree (the label is read from the tree, never typed). Nothing is deployed; the stack is local, under its own Compose project.
#   deploy/proof/run-tier.sh <t0|t1|t2> <step>...
#   t0  main                  the app as main has it (one login, no attachments, no 010)
#   t1  w2.2-attachments      attachments, the clamd sidecar and the scan-on-download path
#   t2  w1.1c                 W1.1b's 010/990 (portico_auth), Public:BaseUrlTemplate, Mail:OutboxPath
# Steps are prove.sh's: up migrate-twice provision ledger refuse clamd-down backup-restore specs restored-download down. `refuse` is given the tier's own list of
# configuration keys. Env: PROOF_TREES (where trees are made, default $TMPDIR/portico-trees), PROOF_PROJECT (default portico-w6proof), PORT, DBPORT.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
tier="${1:?t0|t1|t2}"; shift
case "$tier" in
  t0) ref=main; keys="ConnectionStrings:App DataProtection:KeysPath" ;;
  t1) ref=w2.2-attachments; keys="Attachments:RootPath Attachments:IpHashKey Scanner:Clamd:Endpoint Intake:BodyDeadlineSeconds ConnectionStrings:App DataProtection:KeysPath" ;;
  t2) ref=w1.1c; keys="Public:BaseUrlTemplate Mail:OutboxPath ConnectionStrings:Auth ConnectionStrings:App DataProtection:KeysPath" ;;
  *) echo "unknown tier $tier" >&2; exit 64 ;;
esac
TREES="${PROOF_TREES:-${TMPDIR:-/tmp}/portico-trees}"
sha="$(git -C "$ROOT" rev-parse "$ref")"; tree="$TREES/$tier-${sha:0:7}"
[[ -d "$tree" ]] || "$ROOT/deploy/proof/make-tree.sh" "$ref" "$tree" > /dev/null || exit 1
export PROOF_PROJECT="${PROOF_PROJECT:-portico-w6proof}" PROOF_DIR="${PROOF_DIR_BASE:-${TMPDIR:-/tmp}/portico-proof}/$tier" PROOF_TAG="$tier" PROOF_SRC="$tree"
export PROOF_PORT="${PORT:-7870}" PROOF_DBPORT="${DBPORT:-55876}"
# The staff accounts the clamd-down, restored-download and specs steps sign in with are made by main's provisioner (tests/E2eProvision), whatever tree is served.
msha="$(git -C "$ROOT" rev-parse main)"; ptree="$TREES/t0-${msha:0:7}"
[[ -d "$ptree" ]] || "$ROOT/deploy/proof/make-tree.sh" main "$ptree" > /dev/null || exit 1
export PROOF_PROVISIONER_SRC="$ptree"
cd "$ROOT" || exit 1
rc=0
for s in "$@"; do
  case "$s" in
    refuse) PROOF_LOG="$tier-refuse" deploy/proof/prove.sh refuse $keys ;;
    refuse-no-init) PROOF_NO_INIT=1 PROOF_LOG="$tier-refuse-red-no-init" deploy/proof/prove.sh refuse "${keys%% *}" ;;   # the red record for `init: true`
    *) PROOF_LOG="$tier-$s" deploy/proof/prove.sh "$s" ;;
  esac | tail -8
  [[ ${PIPESTATUS[0]} -eq 0 ]] || rc=1
done
exit $rc
