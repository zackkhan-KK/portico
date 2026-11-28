#!/usr/bin/env bash
# Generates one evidence log for W1.3 (gap 25, staff-assisted password reset): the WHOLE of setup.sh against a scratch cluster, so every
# db suite (isolation .. password_reset_014, with its exact pass counts) and every rollback and 990 check runs, as CI would run them.
#
#   artifacts/w1/w1.3/run-db-evidence.sh <log name>
#
# Connection comes from the standard PG* variables (a superuser on a cluster you own: setup.sh creates and drops databases named
# w13_<log name>_<pid> and w13_<log name>_<pid>_t_<suite>). The log is artifacts/w1/w1.3/<log name>.log. Its FIRST line is the full
# `git rev-parse HEAD`. The script REFUSES to run unless src/, tests/ and db/ are exactly what HEAD has (no tracked change, no untracked
# file there), so the stamp always names the tree that was tested. The last line is "# exit: <n>"; 0 is green.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
name="${1:?usage: run-db-evidence.sh <log name>}"
if ! git diff --quiet HEAD -- src tests db setup.sh bin .github || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/, db/, setup.sh, bin/ or .github differ from HEAD (commit first, so the HEAD stamp names what was tested)." >&2
  exit 3
fi
out="artifacts/w1/w1.3/${name}.log"
db="w13_$(tr -c 'a-z0-9\n' '_' <<< "$name")_$$"
{
  git rev-parse HEAD
  echo "# command: DB=$db ./setup.sh   (PGHOST=${PGHOST:-} PGPORT=${PGPORT:-} PGUSER=${PGUSER:-})"
} > "$out"
DB="$db" ./setup.sh >> "$out" 2>&1
status=$?
echo "# exit: $status" >> "$out"
tail -25 "$out" | grep -E "ok|FAILED|passed|FAILED" || true
exit $status
