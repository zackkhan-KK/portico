# The machine bin/ci-rehearsal.mjs runs the workflow's jobs on: Ubuntu 24.04 (what `ubuntu-latest` is), the .NET SDK, Node 24, the PostgreSQL 16 client, GNU tools, UTC, and a
# NON-root `runner` user with passwordless sudo (GitHub's runner is neither root nor without sudo: a test that expects a chmod to deny access passes as root for the wrong reason).
# Built locally (never pushed): docker build -t portico-ci-base:w6 -f bin/ci-rehearsal.Dockerfile bin
# SDK: the .NET SDK tag. `10.0-noble` is the newest 10.0 SDK (global.json's rollForward allows it); setup-dotnet with global-json-file installs EXACTLY global.json's version, so the
# build that matches the runner is  docker build --build-arg SDK=10.0.300-noble -t portico-ci-base:w6-sdk300 ...  and  node bin/ci-rehearsal.mjs --image portico-ci-base:w6-sdk300
ARG SDK=10.0-noble
FROM mcr.microsoft.com/dotnet/sdk:${SDK}
ARG NODE_VERSION=24.22.3
ENV TZ=UTC DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DEBIAN_FRONTEND=noninteractive
RUN apt-get update \
 && apt-get install -y --no-install-recommends git curl ca-certificates openssl sudo postgresql-client-16 xz-utils tzdata unzip zip jq python3 netcat-openbsd iproute2 \
 && rm -rf /var/lib/apt/lists/*
RUN arch="$(dpkg --print-architecture)"; case "$arch" in arm64) n=arm64 ;; amd64) n=x64 ;; *) echo "unsupported $arch"; exit 1 ;; esac \
 && curl -fsSL "https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-${n}.tar.xz" | tar -xJ -C /usr/local --strip-components=1
RUN useradd -m -u 1001 -s /bin/bash runner && echo 'runner ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/runner && chmod 440 /etc/sudoers.d/runner \
 && mkdir -p /home/runner/work /home/runner/.npm /home/runner/.nuget /home/runner/.cache && chown -R runner:runner /home/runner
USER runner
WORKDIR /home/runner/work
