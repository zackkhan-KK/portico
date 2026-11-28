#!/usr/bin/env bash
# Runs proof steps against one of the source trees the deployment is proved on. Each tree is `git archive <ref>` plus this checkout's deploy/ (make-tree.sh), and every log names its
# tree (the label, with the archive's sha256, is read from the tree, never typed). Trees are built for testing only: nothing is merged, rebased or checked out. Nothing is deployed;
# the stack is local, under its own Compose project.
#   deploy/proof/run-tier.sh <t0|t1|t2|t3|t4> <step>...
#   t0  main                  the app as main has it (one login, no attachments, no 010, no proxy handling)
#   t1  w2.2-attachments      attachments, the clamd sidecar and the scan-on-download path (the scanner runs inside the web process)
#   t2  w1.1c                 W1.1b's 010/990 (portico_auth), Public:BaseUrlTemplate, Mail:OutboxPath
#   t3  w1.1e                 Http:TrustedProxies (the per-client key follows X-Forwarded-For from a trusted proxy only)
#   t4  w2.4-scanner          the dedicated scanner process (--role scanner): run with the scanner overlay
# Steps are prove.sh's. `refuse` is given the tier's own list of configuration keys, and the keys the tier is PINNED as not using, which must NOT refuse.
# The exit code is 0 only when every step's own verdict line says PASS. Env: PROOF_TREES (where trees are made, default $TMPDIR/portico-trees), PROOF_PROJECT (default portico-w6proof),
# PORT (the proxy's HTTPS port), APPPORT, HTTPPORT, DBPORT. The tree cache is keyed on the ref's sha AND this checkout's HEAD (the deploy/ files inside it).
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
tier="${1:?t0|t1|t2|t3|t4}"; shift
scanner=""
case "$tier" in
  t0) ref=main; keys="ConnectionStrings:App DataProtection:KeysPath"
      pins="Attachments:RootPath Attachments:IpHashKey Scanner:Clamd:Endpoint Intake:BodyDeadlineSeconds Public:BaseUrlTemplate Mail:OutboxPath ConnectionStrings:Auth ConnectionStrings:Scanner" ;;
  t1) ref=w2.2-attachments; keys="Attachments:RootPath Attachments:IpHashKey Scanner:Clamd:Endpoint Intake:BodyDeadlineSeconds ConnectionStrings:App DataProtection:KeysPath"
      pins="Public:BaseUrlTemplate Mail:OutboxPath ConnectionStrings:Auth ConnectionStrings:Scanner" ;;
  t2) ref=w1.1c; keys="Public:BaseUrlTemplate Mail:OutboxPath ConnectionStrings:Auth ConnectionStrings:App DataProtection:KeysPath"
      pins="Attachments:RootPath Attachments:IpHashKey Scanner:Clamd:Endpoint Intake:BodyDeadlineSeconds ConnectionStrings:Scanner" ;;
  t3) ref=w1.1e; keys="ConnectionStrings:App DataProtection:KeysPath"; pins="" ;;
  t4) ref=w2.4-scanner; scanner=1; keys="ConnectionStrings:App DataProtection:KeysPath"; pins="" ;;
  *) echo "unknown tier $tier" >&2; exit 64 ;;
esac
TREES="${PROOF_TREES:-${TMPDIR:-/tmp}/portico-trees}"
# Tiers are PINNED BY SHA (deploy/proof/tiers.pin), never by a moving branch name; PROOF_REF_<TIER> overrides one run (the log label then shows the sha that was used).
pinned="$(awk -v t="$tier" '$1 == t {print $2}' "$ROOT/deploy/proof/tiers.pin")"; var="PROOF_REF_$(echo "$tier" | tr 'a-z' 'A-Z')"
ref="${!var:-${pinned:-$ref}}"; [[ "$ref" =~ ^[0-9a-f]{40}$ ]] || { echo "run-tier: tier $tier has no pinned sha in deploy/proof/tiers.pin (and $var is not a 40-hex sha)" >&2; exit 64; }
# A clean tree for what the proofs read: a log names HEAD, so what ran must BE HEAD (deploy/, tests/ and the proof's own scripts).
[[ -z "$(git -C "$ROOT" status --porcelain -- deploy tests)" ]] || { echo "run-tier: deploy/ or tests/ has uncommitted changes: commit first, the log stamp names HEAD" >&2; exit 1; }
sha="$ref"; head="$(git -C "$ROOT" rev-parse HEAD)"; tree="$TREES/$tier-${sha:0:7}-d${head:0:7}"
[[ -d "$tree" ]] || "$ROOT/deploy/proof/make-tree.sh" "$ref" "$tree" > /dev/null || exit 1
# The image is labelled with the sha256 of the archive the tree was extracted from; the `up` step reads the label back from the running image and refuses a mismatch.
export PORTICO_ARCHIVE_SHA="$(sed -n 's/.*archive sha256 \([0-9a-f]\{64\}\).*/\1/p' "$tree/.proof-source" | head -1)"
export PROOF_PROJECT="${PROOF_PROJECT:-portico-w6proof}" PROOF_DIR="${PROOF_DIR_BASE:-${TMPDIR:-/tmp}/portico-proof}/$tier" PROOF_TAG="$tier" PROOF_SRC="$tree" PROOF_MANIFEST="$tier-backup-restore"
export PROOF_PORT="${PORT:-7870}" PROOF_APPPORT="${APPPORT:-7871}" PROOF_HTTPPORT="${HTTPPORT:-7872}" PROOF_DBPORT="${DBPORT:-55876}"
[[ -n "$scanner" ]] && export PROOF_SCANNER=1
# t0, t1, t2 and t4 do not honour X-Forwarded-Proto (gap 24): behind a plain-HTTP proxy their form pages answer 500, so they are served with TLS of their own. Only t3 (w1.1e) is proved through the proxy.
case "$tier" in t0|t1|t2|t4) [[ -n "${PROOF_PROXIED:-}" ]] || export PROOF_DIRECT_TLS=1 ;; esac   # PROOF_PROXIED=1 serves them through the proxy anyway (the proxy-form measurement)
# The staff accounts the clamd-down, restored-download and specs steps sign in with are made by main's provisioner (tests/E2eProvision), whatever tree is served.
msha="$(awk '$1 == "t0" {print $2}' "$ROOT/deploy/proof/tiers.pin")"; ptree="$TREES/t0-${msha:0:7}-d${head:0:7}"
[[ -d "$ptree" ]] || "$ROOT/deploy/proof/make-tree.sh" "$msha" "$ptree" > /dev/null || exit 1
export PROOF_PROVISIONER_SRC="$ptree"
cd "$ROOT" || exit 1
rc=0
for s in "$@"; do
  case "$s" in
    refuse) PROOF_NONREFUSING="$pins" PROOF_LOG="$tier-refuse" deploy/proof/prove.sh refuse $keys $pins ;;
    refuse-no-init) PROOF_NO_INIT=1 PROOF_NONREFUSING="" PROOF_LOG="$tier-refuse-red-no-init" deploy/proof/prove.sh refuse "${keys%% *}" ;;   # the red record for `init: true`
    *) PROOF_LOG="$tier-$s${PROOF_LOG_SUFFIX:-}" deploy/proof/prove.sh "$s" ;;   # PROOF_LOG_SUFFIX=-long writes t1-clamd-down-long.txt next to t1-clamd-down.txt
  esac | tail -12
  st=${PIPESTATUS[0]}   # read at once: any test before it would replace PIPESTATUS
  # refuse-no-init is a RED record: the app without `init` must NOT refuse (it hangs), so its own verdict is FAIL and the step is right when it exits non-zero.
  if [[ "$s" == refuse-no-init ]]; then [[ $st -ne 0 ]] || { echo "refuse-no-init: the red record did NOT reproduce (the app refused without init)"; rc=1; }
  else [[ $st -eq 0 ]] || rc=1; fi
done
exit $rc
