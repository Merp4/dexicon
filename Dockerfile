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
# Readable for the service user whatever umask the checkout had: the runtime stage leaves these owned by root.
RUN npm run build && chmod -R a+rX dist

# ── Server ────────────────────────────────────────────────────────────────────
# `--platform=$BUILDPLATFORM`: this stage runs natively on the builder even when the
# target is arm64. The SDK cross-publishes for the target, so no SDK is emulated.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:92a0af16d2c12d44bcbac29e985153764654e7242a42f3627cb5e03aa0a71a73 AS build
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
# TARGETARCH is amd64 or arm64. Naming the target keeps the publish to that platform's native
# libraries (SQLite's); without it the output carries them for every platform the package has.
ARG TARGETARCH
RUN dotnet restore src/Dexicon/Dexicon.csproj --os linux-musl -a $TARGETARCH

# For the notices step below. Installed here so a source change does not fetch it again. It stays in this stage.
RUN apk add --no-cache python3

COPY src/ src/
COPY .editorconfig ./
# No OpenAPI document here: generating it loads the built assembly, which fails when the target is not the
# builder's architecture, and nothing in the image reads it (the UI stage builds from the committed client).
RUN dotnet publish src/Dexicon/Dexicon.csproj \
    -c Release \
    --os linux-musl -a $TARGETARCH \
    --self-contained false \
    /p:OpenApiGenerateDocumentsOnBuild=false \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false \
    /p:Version=${VERSION} \
    /p:MinVerSkip=true

# The notices for the NuGet packages, read from what was just published. MIT, BSD and Apache-2.0
# require the notices to travel with the binaries.
COPY LICENSE ./
COPY scripts/third-party-notices.py scripts/
COPY scripts/notices/ scripts/notices/
RUN python3 scripts/third-party-notices.py /app/publish/Dexicon.deps.json /app/publish/third-party/nuget.txt

# The runtime stage leaves /app owned by root, so the service user needs the read bit whatever umask the checkout had.
RUN chmod -R a+rX /app/publish

# ── Runtime ───────────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine@sha256:2ed709f1f77e0d3fd033bbf28d8b183ad636e0fe7aae11eb6a58c78b5d5ea11c AS runtime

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

# Dexicon's licence and notice, and the texts of the copyleft licences of the Alpine packages.
# alpine-packages.txt is written from the installed package database, after the upgrades above.
COPY --chmod=644 LICENSE NOTICE ./
COPY --chmod=755 scripts/notices/image-licences/ ./third-party/licences/
RUN { echo "Alpine packages in this image: name, version, declared licence, source package, build recipe commit, project."; \
      echo "A package's build recipe and patches are in the folder named after its source package, under main/ or"; \
      echo "community/ of https://gitlab.alpinelinux.org/alpine/aports at the commit listed. The source archives the recipes"; \
      echo "name are at https://distfiles.alpinelinux.org/distfiles/v$(cut -d. -f1,2 /etc/alpine-release)/."; \
      echo; \
      awk -F: '/^P:/{p=$2} /^V:/{v=$2} /^L:/{l=$2} /^o:/{o=$2} /^c:/{c=$2} /^U:/{u=substr($0,3)} \
               /^$/{print p " | " v " | " l " | " o " | " c " | " u}' /lib/apk/db/installed; \
    } > third-party/alpine-packages.txt \
 && grep -q '^git | ' third-party/alpine-packages.txt

# /data is the only writable mount: catalogue and uploaded blobs.
# /workspaces is the read-only bind mount of the source to index.
# /app stays root's: the service only reads it, and a chown here would store a second copy of it in this layer.
RUN mkdir -p /data /workspaces && chown -R dexicon:dexicon /data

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
