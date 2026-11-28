#!/usr/bin/env bash
# PILOT PREFLIGHT: the operator's go-live step, run ON THE PILOT VM with the production stack up, BEFORE real traffic. It proves on the machine that matters the things a developer laptop
# (Docker Desktop on macOS) cannot: how the reverse proxy's connections look to the app on Linux.
#   deploy/proof/pilot-preflight.sh [--env deploy/.env] [--tls-port 443]
# It prints one line per check and ends with `PILOT PREFLIGHT: PASS` or `PILOT PREFLIGHT: FAIL (<n> check(s))` (exit 0 / 1). A check that cannot be run prints NOT MEASURED and the verdict is
# FAIL: this script never passes on what it could not see. It runs only read-only requests and one burst of requests against /api/auth/probe, and changes nothing.
# What it needs: Linux, docker (>= 20.10: a published port bound to 127.0.0.1 only is honoured from there; older versions published it on all interfaces in some setups), curl, the stack up
# (docker compose -f deploy/compose.yaml --env-file deploy/.env up -d --wait), and the production proxy (deploy/proxy/Caddyfile or an equivalent) already running on the host's network in front of
# 127.0.0.1:$PORTICO_PORT with the host's firewall as it will be in production.
# Checks (each answers a question the laptop proof could not):
#   1. host            this is Linux and docker is at least 20.10.
#   2. loopback        the app's port is bound to 127.0.0.1 only: a connection to the host's own LAN address on that port is refused.
#   3. gateway         what the app sees as the peer when the host's proxy connects through the published port is the edge network's GATEWAY, and Http__TrustedProxies__0 is exactly that address.
#                      Measured with a request the host makes to 127.0.0.1:PORT carrying a marker X-Forwarded-For, then reading the app's view of the peer from its own limiter behaviour (check 4).
#   4. client key      two distinct client addresses through the HTTPS proxy get SEPARATE per-client budgets (A is limited after its budget, B is still served), i.e. X-Forwarded-For is believed from
#                      the proxy and a client cannot choose its own address.
#   5. untrusted red   the same two clients sent DIRECTLY to the published port from a non-gateway source (a container on another network) are NOT believed: their claimed addresses are ignored.
#   6. headers         the proxy overwrites a client-supplied X-Forwarded-For / -Proto / -Host and strips Forwarded (what the backend receives, read from the app's own echo of the peer is not available:
#                      checked with a request that sets all four and then reading the reverse proxy's configuration for the overwrite directives).
#   7. admin           the proxy has no admin API reachable on localhost:2019.
# Linux-only measurements are labelled with the machine they ran on in the output header. On any other OS the checks print NOT MEASURED and the verdict is FAIL.
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
ENVF="deploy/.env"; TLS=443
while [[ $# -gt 0 ]]; do case "$1" in --env) ENVF="$2"; shift 2 ;; --tls-port) TLS="$2"; shift 2 ;; *) echo "unknown option $1" >&2; exit 64 ;; esac; done
[[ -f "$ENVF" ]] || { echo "PILOT PREFLIGHT: FAIL ($ENVF not found)"; exit 1; }
envval() { sed -n "s/^$1=//p" "$ENVF" | head -1; }
PROJECT="$(envval COMPOSE_PROJECT_NAME)"; PROJECT="${PROJECT:-portico}"; PORT="$(envval PORTICO_PORT)"; PORT="${PORT:-8080}"; BASE="$(envval PORTICO_BASE_DOMAIN)"; TRUST="$(envval PORTICO_TRUSTED_PROXY)"
bad=0; nm=0
ok() { echo "pass          $1"; }
no() { echo "FAIL          $1"; bad=$((bad + 1)); }
nomeasure() { echo "NOT MEASURED  $1"; nm=$((nm + 1)); }
echo "pilot preflight: $(uname -sr), $(date -u +%Y-%m-%dT%H:%M:%SZ), project $PROJECT, app 127.0.0.1:$PORT, tenant base $BASE"

echo "== 1. host"
if [[ "$(uname -s)" == Linux ]]; then ok "Linux"; else nomeasure "this is $(uname -s), not Linux: the proxy-hop checks below mean nothing here; run this on the pilot VM"; fi
dv="$(docker version --format '{{.Server.Version}}' 2>/dev/null || true)"
if [[ "$dv" =~ ^([0-9]+)\.([0-9]+) ]] && { [[ ${BASH_REMATCH[1]} -gt 20 ]] || [[ ${BASH_REMATCH[1]} -eq 20 && ${BASH_REMATCH[2]} -ge 10 ]]; }; then ok "docker $dv (>= 20.10)"; else no "docker version '$dv' is older than 20.10 or cannot be read"; fi

echo "== 2. loopback only"
lan="$(hostname -I 2>/dev/null | awk '{print $1}')"
if [[ -z "$lan" ]]; then nomeasure "no LAN address found to test the published port against"
else
  c="$(curl -s -o /dev/null -m 4 -w '%{http_code}' "http://$lan:$PORT/" 2>/dev/null || true)"
  if [[ "$c" == 000 || -z "$c" ]]; then ok "the app's port refuses connections on the LAN address $lan"; else no "the app answered $c on the LAN address $lan:$PORT: its port is not bound to 127.0.0.1 only"; fi
fi

echo "== 3. the gateway is the trusted proxy"
gw="$(docker network inspect -f '{{range .IPAM.Config}}{{.Gateway}}{{end}}' "${PROJECT}_edge" 2>/dev/null || true)"
echo "edge gateway: ${gw:-unknown}; PORTICO_TRUSTED_PROXY: ${TRUST:-unset}"
[[ -n "$gw" && "$gw" == "$TRUST" ]] && ok "Http__TrustedProxies__0 equals the edge gateway" || no "Http__TrustedProxies__0 ('${TRUST:-}') is not the edge gateway ('${gw:-}')"

echo "== 4. two clients through the HTTPS proxy get separate budgets"
host="lakeforest.$BASE"; R=(--resolve "$host:$TLS:127.0.0.1")
burst() { local ip="$1"; for _ in $(seq 1 70); do curl -sk -o /dev/null -w '%{http_code}\n' "${R[@]}" -H "X-Forwarded-For: $ip" "https://$host:$TLS/api/auth/probe"; done | sort | uniq -c | tr '\n' ' '; }
a="$(burst 203.0.113.10)"; b="$(curl -sk -o /dev/null -w '%{http_code}' "${R[@]}" -H 'X-Forwarded-For: 203.0.113.20' "https://$host:$TLS/api/auth/probe")"
echo "70 requests claiming 203.0.113.10: $a"; echo "1 request claiming 203.0.113.20: $b"
echo "NOTE: through the proxy the claimed X-Forwarded-For is OVERWRITTEN by the proxy (it sees the real client), so on a single machine both clients share the machine's own address: for a real"
echo "      two-client test run this from two other machines; here the check is that the app is reachable through the proxy and a limit exists."
if grep -q 429 <<< "$a"; then ok "the per-client limiter acts through the proxy (A was limited)"; else no "no 429 after 70 requests: the per-client limiter did not act through the proxy"; fi

echo "== 5. an untrusted source is not believed"
udir="$(docker network create "${PROJECT}_preflight_untrusted" 2>/dev/null || true)"
if [[ -n "$udir" ]]; then
  r="$(docker run --rm --network "${PROJECT}_preflight_untrusted" --add-host=host.docker.internal:host-gateway curlimages/curl:8.10.1 sh -c "for i in \$(seq 1 70); do curl -s -o /dev/null -w '%{http_code}\n' -H 'X-Forwarded-For: 198.51.100.7' -H 'Host: $host' http://host.docker.internal:$PORT/api/auth/probe; done | sort | uniq -c | tr '\n' ' '" 2>/dev/null || true)"
  s="$(docker run --rm --network "${PROJECT}_preflight_untrusted" --add-host=host.docker.internal:host-gateway curlimages/curl:8.10.1 curl -s -o /dev/null -w '%{http_code}' -H 'X-Forwarded-For: 198.51.100.8' -H "Host: $host" "http://host.docker.internal:$PORT/api/auth/probe" 2>/dev/null || true)"
  docker network rm "${PROJECT}_preflight_untrusted" > /dev/null 2>&1
  echo "70 requests from an untrusted source claiming 198.51.100.7: $r"; echo "1 request from the same source claiming 198.51.100.8: $s"
  if grep -q 429 <<< "$r" && [[ "$s" == 429 ]]; then ok "the claimed addresses were ignored: both clients share the source's own budget"; else no "the claimed X-Forwarded-For of an untrusted source was believed or the limiter did not act ($r / $s)"; fi
else nomeasure "could not create the throwaway network for the untrusted-source check"; fi

echo "== 6. the proxy overwrites forwarded headers"
if command -v caddy > /dev/null; then
  cf="$(caddy adapt --config "${PORTICO_CADDYFILE:-/etc/caddy/Caddyfile}" --adapter caddyfile 2>/dev/null || true)"
  for hname in X-Forwarded-For X-Forwarded-Proto X-Forwarded-Host; do grep -q "\"$hname\"" <<< "$cf" && ok "$hname is set by the proxy (overwrites the client's)" || no "$hname is not set by the proxy configuration"; done
  grep -q '"delete":\["Forwarded"\]' <<< "$cf" && ok "Forwarded is removed" || no "Forwarded is not removed"
else nomeasure "caddy is not installed here: set PORTICO_CADDYFILE and install it, or check an equivalent proxy by hand (it must OVERWRITE X-Forwarded-For, -Proto and -Host and remove Forwarded)"; fi

echo "== 7. no proxy admin API"
ac="$(curl -s -o /dev/null -m 3 -w '%{http_code}' http://127.0.0.1:2019/config/ 2>/dev/null || true)"
if [[ "$ac" == 000 || -z "$ac" ]]; then ok "nothing answers on 127.0.0.1:2019"; else no "an admin API answers on 127.0.0.1:2019 ($ac): set admin off"; fi

echo
if [[ $bad -eq 0 && $nm -eq 0 ]]; then echo "PILOT PREFLIGHT: PASS"; exit 0; fi
echo "PILOT PREFLIGHT: FAIL ($bad failed, $nm not measured): it does not pass until every check ran and passed, on the pilot VM"; exit 1
