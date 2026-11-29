#!/usr/bin/env bash
# Takes ONE Compose project down, and proves it is gone. It never reads an env file or a compose file: `compose -p <project> down` finds the project's containers, networks and volumes
# by their labels, which is why it still works when the proof's own env file is gone.
#   deploy/proof/teardown.sh <project>
# Then it asks Docker, by the label com.docker.compose.project=<project>, for containers (running or not), networks and volumes. Anything found is printed and the exit status is 1,
# never a quiet 0: a leftover stack holds ports, memory and a database that the next run would meet. The project name must be a plain name (lower case letters, digits, - and _).
# DOCKER overrides the docker binary (the harness spec uses a stub, so it starts no container).
set -uo pipefail
project="${1:-}"
[[ "$project" =~ ^[a-z0-9][a-z0-9_-]*$ ]] || { echo "TEARDOWN FAILED: '$project' is not a plain Compose project name (usage: teardown.sh <project>)" >&2; exit 64; }
docker="${DOCKER:-docker}"
label="label=com.docker.compose.project=$project"

down_rc=0
"$docker" compose -p "$project" down -v --remove-orphans > /dev/null 2>&1 || down_rc=$?

left_c="$("$docker" ps -a -q --filter "$label" 2>&1)"; rc_c=$?
left_n="$("$docker" network ls -q --filter "$label" 2>&1)"; rc_n=$?
left_v="$("$docker" volume ls -q --filter "$label" 2>&1)"; rc_v=$?

bad=0
if [[ $down_rc -ne 0 ]]; then echo "TEARDOWN FAILED: 'docker compose -p $project down -v --remove-orphans' exited $down_rc" >&2; bad=1; fi
if [[ $rc_c -ne 0 || $rc_n -ne 0 || $rc_v -ne 0 ]]; then echo "TEARDOWN FAILED: could not list what is left of $project (docker exited $rc_c/$rc_n/$rc_v)" >&2; bad=1; fi
if [[ -n "$left_c" ]]; then echo "TEARDOWN FAILED: containers left in $project:" >&2; sed 's/^/  /' <<< "$left_c" >&2; bad=1; fi
if [[ -n "$left_n" ]]; then echo "TEARDOWN FAILED: networks left in $project:" >&2; sed 's/^/  /' <<< "$left_n" >&2; bad=1; fi
if [[ -n "$left_v" ]]; then echo "TEARDOWN FAILED: volumes left in $project:" >&2; sed 's/^/  /' <<< "$left_v" >&2; bad=1; fi
[[ $bad -eq 0 ]] || exit 1
echo "teardown: $project is gone (no container, network or volume carries its label)"
