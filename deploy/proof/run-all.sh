#!/usr/bin/env bash
# The whole deployment proof, every step, in one committed driver, sequential (one Compose project, one pinned subnet, one set of ports), at the HEAD of this checkout:
#   deploy/proof/run-all.sh [--log <file>]
# Preconditions (each is CHECKED first and the run stops with its name if one is missing): Docker (>= 20.10) running; node and `npm ci` done in tests/ (the served ledger and the strict specs
# need @playwright/test); the .NET SDK (the provisioner, tests/E2eProvision, is `dotnet run`); python3; openssl; a clean tree for deploy/ and tests/ (the log stamp names HEAD, so what runs IS HEAD).
# The tiers are PINNED BY SHA in deploy/proof/tiers.pin (PROOF_REF_<TIER> overrides one: that is how the W2.9 tip is proved, see the gate below).
# Verdicts. Every step writes artifacts/w6/deploy-1/<tier>-<step>.txt, whose last lines are `<NAME>: PASS` / `<NAME>: FAIL` / `<NAME>: NOT MEASURED`; this driver reads the exit code of each
# step (which is derived from those lines) and prints one summary line per step. EXPECTED-FAIL GATES: the long clamd outage (`PROOF_DOWN_PROBES=30`, an outage of about 150 s) is known to FAIL
# until W2.9 (an infrastructure failure must not spend a scan attempt): it is run as a gate that must FAIL until PROOF_W29 is set to the W2.9 sha, and must then PASS. A gate that does the
# wrong thing fails the run.
# Every log it wrote is scanned for the local account and host names before the run says it is done (deploy/proof/privacy-scan.sh over artifacts/w6/deploy-1).
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
LOGF=""; [[ "${1:-}" == --log ]] && LOGF="${2:?--log needs a file}"
say() { if [[ -n "$LOGF" ]]; then echo "$*" | tee -a "$LOGF"; else echo "$*"; fi; }
pre() { command -v "$1" > /dev/null || { say "PRECONDITION: $1 is not installed: $2"; exit 2; }; }
pre docker "Docker >= 20.10"; pre node "node (tests/ and the proof helpers)"; pre python3 "python3"; pre openssl "openssl"; pre dotnet "the .NET SDK (tests/E2eProvision)"
[[ -d tests/node_modules/@playwright ]] || { say "PRECONDITION: run 'npm ci' in tests/ first (the served specs need @playwright/test)"; exit 2; }
[[ -z "$(git status --porcelain -- deploy tests)" ]] || { say "PRECONDITION: deploy/ or tests/ has uncommitted changes: commit first"; exit 2; }
HEAD="$(git rev-parse HEAD)"; : > "${LOGF:-/dev/null}" 2>/dev/null
say "$HEAD"; say "run-all at $(git rev-parse --short HEAD), $(date -u +%Y-%m-%dT%H:%M:%SZ); tiers: $(grep -vE '^#|^$' deploy/proof/tiers.pin | tr '\n' ' ')"
fails=0
PROOF_PROJECT="${PROOF_PROJECT:-portico-w6proof}"; export PROOF_PROJECT   # the tiers (run-tier.sh) and the teardown below must name the same project
step() {   # step <expect: pass|fail> <label> <command...>: run it; an expected-FAIL gate is right when it fails
  local expect="$1" label="$2"; shift 2
  "$@" > /tmp/claude-run-all.step 2>&1; local rc=$?
  if [[ "$expect" == pass ]]; then [[ $rc -eq 0 ]] && say "ok            $label" || { say "FAILED        $label (exit $rc)"; tail -3 /tmp/claude-run-all.step | sed 's/^/                /'; fails=$((fails + 1)); }
  else [[ $rc -ne 0 ]] && say "ok (red)     $label: failed as expected" || { say "GATE WRONG    $label: expected to FAIL (W2.9 is not in this tree) and it passed"; fails=$((fails + 1)); }; fi
}
stepnm() {   # stepnm <log file> <label> <command...>: a step whose honest answer may be NOT MEASURED (the host cannot show it). PASS if it passes; "ok (NOT MEASURED)" if its log says NOT MEASURED and no FAIL; anything else is wrong.
  local lf="$1" label="$2"; shift 2
  "$@" > /tmp/claude-run-all.step 2>&1; local rc=$?
  if [[ $rc -eq 0 ]]; then say "ok            $label"
  elif grep -q 'NOT MEASURED' "$lf" 2>/dev/null && ! grep -qE '^[A-Z][A-Z0-9 -]*: FAIL' "$lf"; then say "NOT MEASURED  $label ($(grep -m1 'NOT MEASURED' "$lf" | cut -c1-150))"
  else say "FAILED        $label (exit $rc)"; fails=$((fails + 1)); fi
}
T=deploy/proof/run-tier.sh
OUTD=artifacts/w6/deploy-1
step pass "t0 config (static rules, 14 mutants, the legacy overlay refused)"        "$T" t0 config
step pass "t0 up migrate-twice migrate-checks seed-once pool-budget"                  "$T" t0 up migrate-twice migrate-checks seed-once pool-budget
step pass "t0 refuse and the no-init red"                                              "$T" t0 refuse refuse-no-init
step pass "t0 signatures proxy-config scanner-check"                                  "$T" t0 signatures proxy-config scanner-check
step pass "t0 provision ledger (181 passed, 119 skipped, ledger equal)"               "$T" t0 provision ledger
step pass "t1 up provision clamd-down (outage ~60 s)"                                  "$T" t1 up provision clamd-down
step pass "t1 seed-doc backup-restore (encrypted, pinned, reds, forgery) restore-safety restored-download specs" "$T" t1 seed-doc backup-restore restore-safety restored-download specs
if [[ -n "${PROOF_W29:-}" ]]; then
  PROOF_REF_T1="$PROOF_W29"; export PROOF_REF_T1
  step pass "t1 at the W2.9 tip: clamd-down long (outage ~150 s) MUST PASS"            env PROOF_LOG_SUFFIX=-long PROOF_DOWN_PROBES=30 "$T" t1 up provision clamd-down
else
  step fail "t1 clamd-down LONG (outage ~150 s): EXPECTED-FAIL GATE until W2.9"        env PROOF_LOG_SUFFIX=-long PROOF_DOWN_PROBES=30 "$T" t1 up provision clamd-down
fi
step pass "t3 up proxy (w1.1e: the per-client key follows X-Forwarded-For through the proxy; TLS, headers, 408)"  "$T" t3 up proxy
stepnm "$OUTD/t3-proxy-form.txt" "t3 proxy-form (w1.1e: a form page behind the proxy: measured or NOT MEASURED)"   "$T" t3 proxy-form
stepnm "$OUTD/t3-proxy-host.txt" "t3 proxy-host (host-network Caddy, the production path; NOT MEASURED where the host cannot show it)" "$T" t3 proxy-host
step pass "t4 up provision scanner-separation scanner-canary clamd-down"              "$T" t4 up provision scanner-separation scanner-canary clamd-down
if [[ -n "${PROOF_W29:-}" ]]; then
  PROOF_REF_T4="$PROOF_W29"; export PROOF_REF_T4
  step pass "t4 at the W2.9 tip: clamd-down long MUST PASS"                            env PROOF_LOG_SUFFIX=-long PROOF_DOWN_PROBES=30 "$T" t4 up provision clamd-down
else
  step fail "t4 clamd-down LONG: EXPECTED-FAIL GATE until W2.9"                        env PROOF_LOG_SUFFIX=-long PROOF_DOWN_PROBES=30 "$T" t4 up provision clamd-down
fi
step pass "teardown of $PROOF_PROJECT (project-scoped; no container, network or volume may carry its label afterwards)" deploy/proof/teardown.sh "$PROOF_PROJECT"
step pass "privacy scan of every log this driver wrote (artifacts/w6/deploy-1; other slices' logs are not this driver's to scan or touch)" deploy/proof/privacy-scan.sh "$OUTD"
say; [[ $fails -eq 0 ]] && say "RUN ALL: PASS ($fails step(s) wrong)" || say "RUN ALL: FAIL ($fails step(s) wrong)"
[[ $fails -eq 0 ]]
