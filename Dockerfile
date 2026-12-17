# Dexicon — one image: SPA, REST API, MCP endpoint and the indexer.
#
# Build:  docker compose build
# Run:    docker compose up -d
#
# Hardening matches docker-compose.yml: non-root UID 10001, read-only rootfs with
# /tmp on tmpfs, cap_drop ALL, no-new-privileges, and /workspaces mounted READ-ONLY.
# Dexicon reads your source; it must be structurally incapable of writing to it.
#
# Base images are pinned by DIGEST as well as tag. A tag is a moving target, so two builds
# of one commit could produce different images and neither would be wrong; a digest makes
# the build reproducible and makes a base image change something that arrives as a pull
# request rather than as a surprise. Dependabot keeps the digests current — the tag beside
# each one is there to be read by people, not by the builder.

# ── UI ────────────────────────────────────────────────────────────────────────
# Node 26 is the line CI tests with, and its npm 11 is the one package-lock.json is written
# by. Another major here builds a bundle that CI never built. Dependabot skips Node majors
# (.github/dependabot.yml), so a move to a newer LTS is made here and in CI together.
FROM --platform=$BUILDPLATFORM node:26-alpine@sha256:df75aada7d777a1df91caffb68473c444bd6c9704280d878e6d66b4f638a58d3 AS ui
WORKDIR /ui

# Dependencies first, so a source-only change does not re-run npm ci.
COPY clients/web-ui/package.json clients/web-ui/package-lock.json* ./
RUN npm ci --no-audit --no-fund

COPY clients/web-ui/ ./
RUN npm run build

# ── Server ────────────────────────────────────────────────────────────────────
# `--platform=$BUILDPLATFORM`: this stage runs natively on the builder even when the
# target is arm64. It can, because `UseAppHost=false` publishes framework-dependent IL
# with no native host — the output is the same bytes for every architecture, and only the
# runtime stage below is per-platform. Emulating an SDK to produce identical output would
# cost minutes a build for nothing.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-alpine@sha256:044eb0d119adb0b9f8a2a9ad039742d61aa70ff17a8e9d67648464250da0193e AS build
WORKDIR /build

# Stamped into the assembly, and from there into the OpenAPI document and the version the
# MCP server reports.
#
# Passed in rather than derived: every other build gets this from the git tag via MinVer,
# but .dockerignore excludes .git — copying history into the context would invalidate the
# layer cache on every commit — so this stage has nothing to read. The release workflow
# passes the tag. The default is deliberately not a real version: an image built by hand
# should say so rather than impersonate a release.
ARG VERSION=0.0.0-dev

# Central package management first, again for layer caching.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Dexicon.Core/Dexicon.Core.csproj src/Dexicon.Core/
COPY src/Dexicon/Dexicon.csproj src/Dexicon/
RUN dotnet restore src/Dexicon/Dexicon.csproj

COPY src/ src/
COPY .editorconfig ./
RUN dotnet publish src/Dexicon/Dexicon.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false \
    /p:Version=${VERSION} \
    /p:MinVerSkip=true

# ── Runtime ───────────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine@sha256:9dd98219c969bce690111b002347724bbcb903c4604ec3bd09b452ed640b816a AS runtime

# git, for a source that indexes a repository's history. The binary rather than a native
# library: this image is musl, so LibGit2Sharp would need musl builds to keep working,
# and two processes per refresh is not a cost worth that. About 10 MB.
#
# The busybox packages are upgraded here because Alpine 3.24 has fixes (CVE-2026-140044,
# -38754, -38753) that the pinned base image predates. Remove the upgrade once the base
# digest carries 1.37.0-r34 or later.
RUN apk upgrade --no-cache busybox busybox-binsh ssl_client \
 && apk add --no-cache git

# Non-root. The UID is fixed so a bind-mounted /data keeps working across rebuilds.
RUN addgroup -g 10001 dexicon \
 && adduser -u 10001 -G dexicon -s /bin/false -D dexicon

WORKDIR /app
COPY --from=build /app/publish ./
COPY --from=ui /ui/dist ./wwwroot

# /data is the only writable mount: catalogue and uploaded blobs.
# /workspaces is the read-only bind mount of the source to index.
RUN mkdir -p /data /workspaces && chown -R dexicon:dexicon /data /app

USER dexicon:dexicon

ENV ASPNETCORE_URLS=http://0.0.0.0:8477 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_gcServer=1 \
    DEXICON__STORAGE__DATAPATH=/data \
    DEXICON__INDEXING__WORKSPACEROOT=/workspaces

EXPOSE 8477

# Healthcheck lives in docker-compose.yml so it can reference the configured port,
# and because busybox wget is the tool available here — not curl, which is absent.

ENTRYPOINT ["dotnet", "Dexicon.dll"]
