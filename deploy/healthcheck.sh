#!/usr/bin/env bash
# Container health: the app answers HTTP for a TENANT host, and (malware scanning fails closed, owner ruling 2) clamd answers PING.
# Exit 0 healthy, 1 unhealthy. Env:
#   PORTICO_HEALTH_HOST     a tenant host, e.g. lakeforest.portico.example (REQUIRED: a bare or single-label Host gets 400 invalid_host)
#   PORTICO_HEALTH_SCHEME   http (default) or https (self-signed is fine: -k)
#   PORTICO_HEALTH_PATH     default /api/staff/submissions (answers 401 to an anonymous caller: the app is up and refusing)
#   PORTICO_REQUIRE_SCANNER 1 (default): Scanner__Clamd__Endpoint must be set and clamd must answer; 0: skip the scanner check (never in production)
#   Scanner__Clamd__Endpoint tcp://host:port (the same setting the app reads)
set -u
fail() { echo "unhealthy: $*" >&2; exit 1; }
host="${PORTICO_HEALTH_HOST:-}"; [[ -n "$host" ]] || fail "PORTICO_HEALTH_HOST is not set (the check must send a tenant Host)"
scheme="${PORTICO_HEALTH_SCHEME:-http}"; path="${PORTICO_HEALTH_PATH:-/api/staff/submissions}"
port="${ASPNETCORE_URLS##*:}"; port="${port%%[^0-9]*}"; port="${port:-8080}"
code="$(curl -ksS -o /dev/null -m 5 -w '%{http_code}' -H "Host: $host" "$scheme://127.0.0.1:$port$path" 2>/dev/null || true)"
# The same rule as bin/ready-status.sh (the CI readiness loop): 2xx, 3xx, 401, 403. A 404 or 400 is a wrong host or route, 5xx a broken start.
case "${code:-000}" in
  2[0-9][0-9] | 3[0-9][0-9] | 401 | 403) ;;
  *) fail "the app answered ${code:-000} for Host $host" ;;
esac
if [[ "${PORTICO_REQUIRE_SCANNER:-1}" == 1 ]]; then
  ep="${Scanner__Clamd__Endpoint:-}"
  [[ "$ep" =~ ^tcp://([^:/]+):([0-9]+)$ ]] || fail "Scanner__Clamd__Endpoint is '$ep', want tcp://host:port"
  chost="${BASH_REMATCH[1]}"; cport="${BASH_REMATCH[2]}"
  reply="$(exec 3<>"/dev/tcp/$chost/$cport" 2>/dev/null && printf 'zPING\0' >&3 && timeout 3 head -c 4 <&3 2>/dev/null)" || reply=""
  [[ "$reply" == PONG ]] || fail "clamd at $chost:$cport did not answer PING"
fi
exit 0
