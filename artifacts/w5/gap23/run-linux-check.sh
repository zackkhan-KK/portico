#!/usr/bin/env bash
# Scratch helper (not evidence): the ProcessIdentity tests on LINUX as an unprivileged uid, to check the statx offsets and geteuid there.
# usage: linux_owner_check.sh <repo root>
set -u
W="$1"
docker run --rm --user 1000:1000 -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -v "$W":/w:ro -w /w mcr.microsoft.com/dotnet/sdk:10.0 \
  sh -c 'id -u; cp -r /w/tests/Portico.Api.Tests/bin/Debug/net10.0 /tmp/t && cd /tmp/t && dotnet vstest Portico.Api.Tests.dll --TestCaseFilter:"FullyQualifiedName~ProcessIdentityTests" --logger:"console;verbosity=normal" 2>&1 | grep -E "Passed|Failed|Total|euid|owned|Error" | head -40'
echo "--- as root (uid 0):"
docker run --rm -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e DOTNET_NOLOGO=1 \
  -v "$W":/w:ro -w /w mcr.microsoft.com/dotnet/sdk:10.0 \
  sh -c 'id -u; cp -r /w/tests/Portico.Api.Tests/bin/Debug/net10.0 /tmp/t && cd /tmp/t && dotnet vstest Portico.Api.Tests.dll --TestCaseFilter:"FullyQualifiedName~ProcessIdentityTests" 2>&1 | grep -E "Passed!|Failed!|Failed |Total" | head -20'
