# Portico container images (owner ruling 1: one Linux VM running Docker Compose). Build context is the repository root:
#   docker build -f deploy/Dockerfile --target app     -t portico-app .
#   docker build -f deploy/Dockerfile --target migrate -t portico-migrate .
# Normally built by deploy/compose.yaml.
#
# The app image runs as an unprivileged numeric user, needs no writable root filesystem, and writes only under /data and /tmp:
#   /data/attachments   uploaded files        (Attachments:RootPath, mode 700, owned by the app user)
#   /data/keys          data-protection keys  (DataProtection:KeysPath; losing it signs everyone out and strands MFA secrets)
#   /data/outbox        one-time claim links  (Mail:OutboxPath)
# Compose mounts a named volume on each (a new named volume is initialised from the image, so ownership and mode 700 carry over) and runs
# the container with read_only: true and a tmpfs /tmp.

# Every base image is pinned by DIGEST (the tag is kept for the reader; the digest is what is pulled). deploy/README.md, "Updating a pin", says how to move one.
ARG DOTNET=10.0

# ---------------------------------------------------------------------------------------------------------------- build
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET}@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src
COPY global.json ./
COPY design ./design
COPY src ./src
RUN dotnet publish src/Portico.Api/Portico.Api.csproj -c Release -o /out --nologo -p:UseAppHost=false

# ------------------------------------------------------------------------------------------------------------------ app
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET}@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS app
# The image says which source it was built from: the sha256 of the `git archive` the proof tree was extracted from (deploy/proof/make-tree.sh). deploy/proof/prove.sh `up` reads this label
# back from the running image and refuses to go on when it is not the tree under test (a stale image under a reused tag is how an old build gets "proved").
ARG ARCHIVE_SHA=unlabelled
LABEL org.portico.archive-sha="${ARCHIVE_SHA}"
# curl for the HEALTHCHECK. Nothing else is added.
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl ca-certificates \
 && rm -rf /var/lib/apt/lists/*
ARG APP_UID=10001
RUN groupadd --gid ${APP_UID} portico \
 && useradd --uid ${APP_UID} --gid ${APP_UID} --no-create-home --shell /usr/sbin/nologin portico \
 && mkdir -p /data/attachments /data/keys /data/outbox \
 && chown -R ${APP_UID}:${APP_UID} /data \
 && chmod 700 /data/attachments /data/keys /data/outbox
WORKDIR /app
COPY --from=build /out ./
COPY deploy/healthcheck.sh /usr/local/bin/healthcheck.sh
RUN chmod 755 /usr/local/bin/healthcheck.sh
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
# DELIBERATELY no default for DataProtection__KeysPath, Attachments__RootPath or Mail__OutboxPath: outside Development the app refuses to start
# without them, and the image must not paper over a missing value. compose.yaml sets all three to the volumes above.
USER ${APP_UID}:${APP_UID}
EXPOSE 8080
VOLUME ["/data/attachments", "/data/keys", "/data/outbox"]
# A load-balancer or health check that sends a bare Host gets 400 invalid_host (PILOT-READINESS gap 9c), so the check sends a tenant Host
# (PORTICO_HEALTH_HOST) and, because malware scanning fails closed, is unhealthy until clamd answers (healthcheck.sh).
HEALTHCHECK --interval=15s --timeout=8s --start-period=60s --retries=3 CMD ["/usr/local/bin/healthcheck.sh"]
ENTRYPOINT ["dotnet", "Portico.Api.dll"]

# --------------------------------------------------------------------------------------------------------------- migrate
# One-shot: the ordered migration chain as the postgres superuser (every security-definer function since 002 needs a real one), then the role
# passwords. Same chain as setup.sh (db/migrations/*.sql in name order, so 990_role_grants.sql runs last once it exists).
FROM postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5 AS migrate
COPY db/migrations /migrations
COPY deploy/migrate.sh /usr/local/bin/migrate.sh
RUN chmod 755 /usr/local/bin/migrate.sh
ENTRYPOINT ["/usr/local/bin/migrate.sh"]
