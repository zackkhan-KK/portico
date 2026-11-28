#!/usr/bin/env bash
# PRIVACY SCAN: nothing committed (or about to be) under artifacts/w6/ may name the local account, the host, or the owner and group of a file. Run it BEFORE every commit of logs:
#   deploy/proof/privacy-scan.sh [directory ...]      (default: artifacts/w6)
# Exit 0 and "PRIVACY SCAN: PASS" when clean; exit 1 and the offending lines (file:line, the match shown) otherwise. It reads, it never rewrites a file.
# What it looks for: the local account name (id -un) and its group (id -gn, only as the owner/group columns of an `ls -l` line, because the group name is also an ordinary word), the short host name,
# the home directory (/Users/<name>, /home/<name>) and the `.local` host name.
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
u="$(id -un)"; h="$(hostname -s 2>/dev/null)"
dirs=("$@"); [[ ${#dirs[@]} -gt 0 ]] || dirs=(artifacts/w6)
bad=0
hits="$(grep -rnIE "(^|[^A-Za-z0-9_.-])($u|$h)([^A-Za-z0-9_-]|$)|/Users/[A-Za-z0-9._-]+|/home/[A-Za-z0-9._-]+|\.local\b" "${dirs[@]}" 2>/dev/null | grep -vE '/Users/<|<home>' | head -40)"
[[ -z "$hits" ]] || { echo "$hits" | sed -E "s#($u|$h)#<REDACTED-FOR-DISPLAY>#g" | cut -c1-200; bad=1; }
# an `ls -l` line whose OWNER is the local account or whose GROUP is the local group (a container's own users, portico or a numeric uid, are not people on this machine)
g="$(id -gn)"
ls_hits="$(grep -rnIE "^[-dlcbps][-rwxsStT@+.]{8,10} +[0-9]+ +($u|[^ ]+ +$g) " "${dirs[@]}" 2>/dev/null | head -20)"
[[ -z "$ls_hits" ]] || { echo "$ls_hits" | sed -E "s#($u|$h|$g)#<REDACTED-FOR-DISPLAY>#g" | cut -c1-160; bad=1; }   # the scan itself must not print what it is looking for
[[ $bad -eq 0 ]] && echo "PRIVACY SCAN: PASS (${dirs[*]}: no local account, host, home path or ls -l owner)" || echo "PRIVACY SCAN: FAIL"
exit $bad
