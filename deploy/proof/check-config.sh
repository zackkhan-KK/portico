#!/usr/bin/env bash
# Static checks on the RENDERED Compose configuration (what `docker compose config` produces, after every overlay and every variable is applied), so a manifest or an overlay
# that drifts from the rules fails here and not in production:
#   deploy/proof/check-config.sh <env file> <label> <compose file>...
# Every combination is checked on its own. The rules (each names the review item that asked for it):
#   no-testing-env     no service sets ASPNETCORE_ENVIRONMENT=Testing (it switches off protections that exist for tests: the rate limiter may be off, limits are not capped)
#   trusted-proxies    in a proxied environment (the app publishes a port, or a proxy service exists) Http__TrustedProxies__<n> is set, non-empty, and never a wildcard or /0
#   no-seed-in-prod    PORTICO_SEED_FILES is set only when the proof overlay is part of the combination
#   limits-and-logs    every service has mem_limit, pids_limit and a json-file log with max-size and max-file
#   hardening          db, clamd, migrate and app: cap_drop ALL and no-new-privileges; the app has a read-only root and a noexec,nosuid /tmp
#   segmentation       dbnet is internal; db and migrate are on no other network; clamd is on scannet only
#   pins               every image that is not built here is pinned by digest
#   oom                clamd has a higher oom_score_adj than the app, and db a lower one (clamd is the first victim)
# Exit 0 when every rule holds for the combination, 1 otherwise. Prints one line per rule.
set -uo pipefail
env="${1:?env file}"; label="${2:?label}"; shift 2
args=(); has_proof=0
for f in "$@"; do args+=(-f "$f"); [[ "$f" == *compose.proof.yaml ]] && has_proof=1; done
json="$(PORTICO_SRC="${PORTICO_SRC:-.}" docker compose "${args[@]}" --env-file "$env" config --format json 2>&1)" || { echo "compose config failed for $label:"; echo "$json" | head -5; exit 1; }
node -e '
const c = JSON.parse(process.argv[1]); const label = process.argv[2]; const proof = process.argv[3] === "1";
const S = c.services; let bad = 0;
const out = (rule, ok, why) => { console.log(`${ok ? "pass" : "FAIL"}  ${label}: ${rule}${ok ? "" : " - " + why}`); if (!ok) bad++; };
const env = (s) => s.environment || {};
// no-testing-env
const testing = Object.entries(S).filter(([, s]) => /^testing$/i.test(env(s).ASPNETCORE_ENVIRONMENT || "")).map(([n]) => n);
out("no-testing-env", testing.length === 0, "ASPNETCORE_ENVIRONMENT=Testing on " + testing.join(", "));
// trusted-proxies
const proxied = Object.values(S).some((s) => (s.ports || []).length > 0 && s !== S.db) || "proxy" in S;
const tp = Object.entries(env(S.app || {})).filter(([k]) => k.startsWith("Http__TrustedProxies__"));
const tpBad = tp.filter(([, v]) => !String(v).trim() || /^\*$|\/0$|^0\.0\.0\.0$|^::$/.test(String(v).trim()));
out("trusted-proxies", !proxied || (tp.length > 0 && tpBad.length === 0), tp.length === 0 ? "the app is reachable through a proxy and Http__TrustedProxies__0 is not set" : "entries empty or too wide: " + JSON.stringify(tpBad));
// no-seed-in-prod
const seeded = Object.entries(S).filter(([, s]) => env(s).PORTICO_SEED_FILES).map(([n]) => n);
out("no-seed-in-prod", proof || seeded.length === 0, "PORTICO_SEED_FILES set on " + seeded.join(", ") + " without the proof overlay");
// limits-and-logs
const lim = Object.entries(S).filter(([, s]) => !s.mem_limit || !s.pids_limit || !s.logging || s.logging.driver !== "json-file" || !s.logging.options || !s.logging.options["max-size"] || !s.logging.options["max-file"]).map(([n]) => n);
out("limits-and-logs", lim.length === 0, "missing on " + lim.join(", "));
// hardening
const hard = [];
for (const n of ["db", "clamd", "migrate", "app", "scanner"]) {
  const s = S[n]; if (!s) continue;
  if (!(s.cap_drop || []).includes("ALL")) hard.push(n + ": cap_drop ALL");
  if (!(s.security_opt || []).includes("no-new-privileges:true")) hard.push(n + ": no-new-privileges");
}
for (const n of ["app", "scanner"]) { const s = S[n]; if (!s) continue;
  if (s.read_only !== true) hard.push(n + ": read_only");
  const t = (s.tmpfs || []).find((x) => x.startsWith("/tmp")) || ""; if (!/noexec/.test(t) || !/nosuid/.test(t)) hard.push(n + ": /tmp noexec,nosuid (" + t + ")"); }
out("hardening", hard.length === 0, hard.join("; "));
// segmentation
const seg = []; const nets = (n) => Object.keys((S[n] || {}).networks || {}).sort().join(",");
if (!(c.networks.dbnet || {}).internal) seg.push("dbnet is not internal");
if (nets("db") !== "dbnet" && !(proof && nets("db") === "dbnet,proofdb")) seg.push("db is on " + nets("db")); if (nets("migrate") !== "dbnet") seg.push("migrate is on " + nets("migrate"));
if (nets("clamd") !== "scannet") seg.push("clamd is on " + nets("clamd"));
out("segmentation", seg.length === 0, seg.join("; "));
// pins
const unpinned = Object.entries(S).filter(([, s]) => !s.build && !/^portico-(app|migrate):/.test(s.image || "") && !/@sha256:[0-9a-f]{64}$/.test(s.image || "")).map(([n, s]) => n + " (" + s.image + ")");
out("pins", unpinned.length === 0, unpinned.join(", "));
// oom
const oom = (n) => (S[n] || {}).oom_score_adj;
out("oom", oom("clamd") > (oom("app") || 0) && oom("db") < (oom("app") || 0), `clamd ${oom("clamd")}, app ${oom("app") || 0}, db ${oom("db")}`);
process.exit(bad ? 1 : 0);
' "$json" "$label" "$has_proof"
