#!/usr/bin/env bash
# Is this HTTP status the app being up? Exit 0 for 2xx, 3xx, 401 and 403; exit 1 for everything else.
#   usage: bin/ready-status.sh <status>        (curl prints 000 when nothing answered)
# 401 and 403 count because they are the app up and refusing an anonymous caller (the readiness probe is an authenticated route).
# 404, 400, 405 and the rest do not: they are what a wrong host, a wrong route or some OTHER server on the port answers, and 5xx is a broken start.
# The CI app job uses this for its readiness loop (.github/workflows/portico-tests.yml); tests/harness/ready-status.spec.ts pins the table.
code="${1:-000}"
case "$code" in
  2[0-9][0-9] | 3[0-9][0-9] | 401 | 403) exit 0 ;;
  *) exit 1 ;;
esac
