#!/usr/bin/env bash
# Container health: the app answers HTTP for a TENANT host, and (malware scanning fails closed, owner ruling 2) clamd answers PING and its signatures are fresh.
# Exit 0 healthy, 1 unhealthy. Env:
#   PORTICO_HEALTH_APP      1 (default): the app must answer HTTP; 0: skip that part (the scanner process serves no HTTP, so it checks clamd only)
#   PORTICO_HEALTH_HOST     a tenant host, e.g. lakeforest.portico.example (REQUIRED when the app part runs: a bare or single-label Host gets 400 invalid_host)
#   PORTICO_HEALTH_SCHEME   http (default) or https (self-signed is fine: -k)
#   PORTICO_HEALTH_PATH     default /api/staff/submissions (answers 401 to an anonymous caller: the app is up and refusing)
#   PORTICO_REQUIRE_SCANNER 1 (default): Scanner__Clamd__Endpoint must be set and clamd must answer; 0: skip the scanner check (never in production)
#   Scanner__Clamd__Endpoint tcp://host:port (the same setting the app reads)
#   PORTICO_SIGNATURE_MAX_AGE_HOURS  default 72: the newest signature database clamd reports (its VERSION answer carries the build date) may be no older than this
#   PORTICO_SIGNATURE_STALE          fail (default): a stale database makes the container UNHEALTHY (fail closed); warn: it is reported on stderr and the container stays healthy.
#                                    The OWNER decides both; a database that cannot be dated at all is treated as stale.
set -u
fail() { echo "unhealthy: $*" >&2; exit 1; }
if [[ "${PORTICO_HEALTH_APP:-1}" == 1 ]]; then
  host="${PORTICO_HEALTH_HOST:-}"; [[ -n "$host" ]] || fail "PORTICO_HEALTH_HOST is not set (the check must send a tenant Host)"
  scheme="${PORTICO_HEALTH_SCHEME:-http}"; path="${PORTICO_HEALTH_PATH:-/api/staff/submissions}"
  port="${ASPNETCORE_URLS##*:}"; port="${port%%[^0-9]*}"; port="${port:-8080}"
  code="$(curl -ksS -o /dev/null -m 5 -w '%{http_code}' -H "Host: $host" "$scheme://127.0.0.1:$port$path" 2>/dev/null || true)"
  # The same rule as bin/ready-status.sh (the CI readiness loop): 2xx, 3xx, 401, 403. A 404 or 400 is a wrong host or route, 5xx a broken start.
  case "${code:-000}" in
    2[0-9][0-9] | 3[0-9][0-9] | 401 | 403) ;;
    *) fail "the app answered ${code:-000} for Host $host" ;;
  esac
fi
if [[ "${PORTICO_REQUIRE_SCANNER:-1}" == 1 ]]; then
  ep="${Scanner__Clamd__Endpoint:-}"
  [[ "$ep" =~ ^tcp://([^:/]+):([0-9]+)$ ]] || fail "Scanner__Clamd__Endpoint is '$ep', want tcp://host:port"
  chost="${BASH_REMATCH[1]}"; cport="${BASH_REMATCH[2]}"
  clamd() { local r; r="$(exec 3<>"/dev/tcp/$chost/$cport" 2>/dev/null && printf 'z%s\0' "$1" >&3 && timeout 3 head -c 200 <&3 2>/dev/null | tr -d '\0\n')" || r=""; printf '%s' "$r"; }
  [[ "$(clamd PING)" == PONG ]] || fail "clamd at $chost:$cport did not answer PING"
  # Signature freshness. VERSION answers `ClamAV <engine>/<database number>/<database build date>`, e.g. ClamAV 1.5.4/28165/Mon Oct 26 06:27:07 2026 (UTC in the clamd container).
  version="$(clamd VERSION)"; built="${version#*/*/}"
  max="${PORTICO_SIGNATURE_MAX_AGE_HOURS:-72}"; mode="${PORTICO_SIGNATURE_STALE:-fail}"
  [[ "$max" =~ ^[0-9]+$ && "$max" -gt 0 ]] || fail "PORTICO_SIGNATURE_MAX_AGE_HOURS is '$max', want a positive whole number of hours"
  [[ "$mode" == fail || "$mode" == warn ]] || fail "PORTICO_SIGNATURE_STALE is '$mode', want fail or warn"
  problem=""
  if [[ "$version" != */*/* ]] || ! then_s="$(date -u -d "$built UTC" +%s 2>/dev/null)"; then
    problem="clamd's signature database date could not be read from its VERSION answer ('$version')"
  else
    age_h=$(( ( $(date -u +%s) - then_s ) / 3600 ))
    [[ $age_h -le $max ]] || problem="clamd's signature database is $age_h hours old (built $built), past the limit of $max hours: freshclam is failing or blocked, or clamd has not yet loaded the database freshclam fetched (clamd reloads within a minute: SelfCheck 60)"
  fi
  if [[ -n "$problem" ]]; then
    [[ "$mode" == warn ]] && echo "WARNING: $problem" >&2 || fail "$problem"
  fi
fi
exit 0
