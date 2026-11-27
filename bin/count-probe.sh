#!/usr/bin/env bash
# Is the evidence the request-limits spec counts the evidence the app writes? (QA; CI env for W2's tests/e2e/request-limits.spec.ts)
# The spec asserts that a refused request stored NOTHING by counting files under the attachment root and rows in the database. If it counted another
# directory or another database it would pass for the wrong reason. Run after the app is serving, before the specs:
#   bin/count-probe.sh [--expected-unverified FILE] <app log> <attachment root>
#
# What the probe believes is what the APP says, never what the script that started it echoed (followup-1 round 1, item 7):
#   database        the app holds a live connection to the database the spec counts (pg_stat_activity: portico_app in DATABASE_URL's database)
#   attachment root the app's own startup line "Attachments:RootPath=<dir>" names the directory the spec counts, and it is mode 700
#   body deadline   the app's own startup line "Intake:BodyDeadlineSeconds=<n>" equals PORTICO_BODY_DEADLINE_SECONDS; unset in CI is a failure
#   counts          the three tables tests/lib/raw-http.ts reads answer an integer
# A startup line the app does not write yet is UNVERIFIED, not passed. With --expected-unverified FILE (one check name per line: attachments-root,
# deadline) the unverified set must EQUAL the file, both ways: a check the app can now prove must come off the list, and a new gap fails. Without the
# option any unverified check fails. Main today does not log either line (W2.2 does not either until it writes them), so tests/expected-probe-unverified.txt lists both.
# env: DATABASE_URL (what the spec counts), PORTICO_BODY_DEADLINE_SECONDS, CI/GITHUB_ACTIONS, PORTICO_BASE_URL (one request is made first so the app holds a connection)
# Exit 0 all good; 1 a check failed (each is printed); 64 usage.
set -u
expected_file=""
while [[ "${1:-}" == --* ]]; do
  case "$1" in
    --expected-unverified) expected_file="${2:-}"; [[ -f "$expected_file" ]] || { echo "count probe: no such file: $expected_file" >&2; exit 64; }; shift 2 ;;
    *) echo "count probe: unknown option $1" >&2; exit 64 ;;
  esac
done
log="${1:-}"; root="${2:-}"
[[ -n "$log" && -n "$root" ]] || { echo "usage: bin/count-probe.sh [--expected-unverified FILE] <app log> <attachment root>" >&2; exit 64; }
fail=0; bad() { echo "COUNT PROBE FAIL: $*" >&2; fail=1; }
unverified=(); unv() { unverified+=("$1"); echo "UNVERIFIED $1: $2"; }
[[ -f "$log" ]] || { echo "COUNT PROBE FAIL: the app log $log does not exist (the app never started)" >&2; exit 1; }

# 1. the app is writing to the database the spec counts
if [[ -z "${DATABASE_URL:-}" ]]; then bad "DATABASE_URL is not set: the spec would count nothing"
else
  [[ -n "${PORTICO_BASE_URL:-}" ]] && curl -ks -o /dev/null -m 10 "${PORTICO_BASE_URL%/}/api/public/forms/commercial_registration" 2>/dev/null   # wake a pooled connection
  conns="$(psql -X -At "$DATABASE_URL" -c "select count(*) from pg_stat_activity where datname = current_database() and usename = 'portico_app'" 2>&1)"
  if [[ ! "$conns" =~ ^[0-9]+$ ]]; then bad "could not ask $(sed -E 's#.*/##; s#\?.*##' <<< "$DATABASE_URL") who is connected: $conns"
  elif [[ "$conns" -lt 1 ]]; then bad "the app (portico_app) holds no connection to the database in DATABASE_URL: the spec would count a database the app does not write to"
  fi
fi

# 2. the attachment root the app says it uses is the one the spec counts, and it is owner-only
app_root="$(sed -n 's/.*Attachments:RootPath=\([^[:space:]]*\).*/\1/p' "$log" | tail -1)"
if [[ -n "$app_root" ]]; then [[ "$app_root" == "$root" ]] || bad "the spec counts '$root', the app says it stores under '$app_root'"
else unv attachments-root "the app does not log Attachments:RootPath at startup"; fi
if [[ -d "$root" ]]; then
  mode="$(stat -c %a "$root" 2>/dev/null || stat -f %Lp "$root" 2>/dev/null)"   # GNU first (the CI runner), then BSD/macOS
  [[ "$mode" == 700 ]] || bad "$root is mode $mode, the app refuses to start unless it is 700"
else bad "$root is not a directory"; fi

# 3. the body deadline the spec assumes is the one the app runs with
app_deadline="$(sed -n 's/.*Intake:BodyDeadlineSeconds=\([0-9][0-9]*\).*/\1/p' "$log" | tail -1)"
if [[ -z "${PORTICO_BODY_DEADLINE_SECONDS:-}" ]]; then
  if [[ -n "${CI:-}${GITHUB_ACTIONS:-}" ]]; then bad "PORTICO_BODY_DEADLINE_SECONDS is not set in CI: the request-limits spec would assume the 300 s default while the app runs with the job's value"; fi
elif [[ -n "$app_deadline" ]]; then
  [[ "$app_deadline" == "$PORTICO_BODY_DEADLINE_SECONDS" ]] || bad "PORTICO_BODY_DEADLINE_SECONDS is $PORTICO_BODY_DEADLINE_SECONDS, the app says it runs with $app_deadline"
else unv deadline "the app does not log Intake:BodyDeadlineSeconds at startup"; fi

# 4. the database can be counted
if [[ -n "${DATABASE_URL:-}" ]]; then
  for t in submission submission_document upload_intent; do   # the three counts tests/lib/raw-http.ts reads (submissions|documents|intents)
    n="$(psql -X -At "$DATABASE_URL" -c "select count(*) from $t" 2>&1)"
    [[ "$n" =~ ^[0-9]+$ ]] || bad "select count(*) from $t did not answer an integer: $n"
  done
fi

# the unverified set against its ledger
if [[ -n "$expected_file" ]]; then
  expected=(); while IFS= read -r l; do l="${l%%#*}"; l="${l//[[:space:]]/}"; [[ -n "$l" ]] && expected+=("$l"); done < "$expected_file"
  for u in ${unverified[@]+"${unverified[@]}"}; do
    [[ " ${expected[*]-} " == *" $u "* ]] || bad "$u is unverified and is not in $expected_file"
  done
  for e in ${expected[@]+"${expected[@]}"}; do
    [[ " ${unverified[*]-} " == *" $e "* ]] || bad "$e is listed as unverified in $expected_file but the app now proves it: remove it from the list"
  done
elif [[ ${#unverified[@]} -gt 0 ]]; then
  bad "${#unverified[@]} check(s) could not be verified (${unverified[*]}); list them with --expected-unverified or make the app log them"
fi
[[ $fail -eq 0 ]] && echo "count probe ok: attachments $root, body deadline ${app_deadline:-unverified}, unverified: ${unverified[*]:-none}"
exit $fail
