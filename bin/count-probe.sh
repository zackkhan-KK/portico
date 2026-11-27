#!/usr/bin/env bash
# Is the evidence the request-limits spec counts the evidence the app writes? (QA, CI env for W2's tests/e2e/request-limits.spec.ts)
# The spec asserts that a refused request stored NOTHING by counting files under the attachment root and rows in the database; if it counted
# another directory or another database it would pass for the wrong reason. Run after the app is serving, before the specs:
#   bin/count-probe.sh <serve log> <attachment root>
# env: DATABASE_URL (what the spec counts), PORTICO_BODY_DEADLINE_SECONDS (what the spec assumes; optional), PORTICO_PROBE_NO_DB=1 (skip the query)
# The serve log carries one line (after openssl's key-generation chatter) written by bin/serve-app.sh: "database <name>, ... attachments <dir>, body deadline <n|default>".
# Exit 0: every check below holds. Exit 1: one does not (each failure is printed). Exit 64: usage.
set -u
log="${1:-}"; root="${2:-}"
[[ -n "$log" && -n "$root" ]] || { echo "usage: bin/count-probe.sh <serve log> <attachment root>" >&2; exit 64; }
fail=0; bad() { echo "COUNT PROBE FAIL: $*" >&2; fail=1; }
line="$(grep -m1 '^database ' "$log" 2>/dev/null)" || { echo "COUNT PROBE FAIL: no 'database ...' line in $log (the serve script did not start)" >&2; exit 1; }
app_db="$(sed -n 's/^database \([A-Za-z0-9_]*\),.*/\1/p' <<< "$line")"
app_att="$(sed -n 's/.*attachments \([^,]*\), body deadline.*/\1/p' <<< "$line")"
app_deadline="$(sed -n 's/.*body deadline \(.*\)$/\1/p' <<< "$line")"

# 1. the database the spec counts is the database the app writes to
spec_db="${DATABASE_URL:-}"; spec_db="${spec_db##*/}"; spec_db="${spec_db%%\?*}"
[[ -n "$spec_db" ]] || bad "DATABASE_URL is not set: the spec would count nothing"
[[ -z "$spec_db" || "$spec_db" == "$app_db" ]] || bad "DATABASE_URL names database '$spec_db', the app writes to '$app_db'"
# 2. the directory the spec counts is the one the app stores into, and it is the owner-only directory the app insists on
[[ -n "$app_att" && "$root" == "$app_att" ]] || bad "the spec counts '$root', the app stores under '${app_att:-unknown}'"
if [[ -d "$root" ]]; then
  mode="$(stat -c %a "$root" 2>/dev/null || stat -f %Lp "$root" 2>/dev/null)"   # GNU first (the CI runner), then BSD/macOS
  [[ "$mode" == 700 ]] || bad "$root is mode $mode, the app refuses to start unless it is 700"
else bad "$root is not a directory"; fi
# 3. the body deadline the spec assumes is the one the app runs with
if [[ -n "${PORTICO_BODY_DEADLINE_SECONDS:-}" ]]; then
  [[ "$app_deadline" == "$PORTICO_BODY_DEADLINE_SECONDS" ]] || bad "PORTICO_BODY_DEADLINE_SECONDS is $PORTICO_BODY_DEADLINE_SECONDS, the app runs with '$app_deadline'"
fi
# 4. the database can be counted: the tables the spec counts exist and answer with an integer
if [[ "${PORTICO_PROBE_NO_DB:-}" != 1 && -n "${DATABASE_URL:-}" ]]; then
  for t in submission submission_document upload_intent; do   # the three counts tests/lib/raw-http.ts reads (submissions|documents|intents)
    n="$(psql -X -At "$DATABASE_URL" -c "select count(*) from $t" 2>&1)"
    [[ "$n" =~ ^[0-9]+$ ]] || bad "select count(*) from $t did not answer an integer: $n"
  done
fi
[[ $fail -eq 0 ]] && echo "count probe ok: database $app_db, attachments $root (700), body deadline ${app_deadline:-?}"
exit $fail
