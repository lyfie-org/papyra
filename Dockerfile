# syntax=docker/dockerfile:1.7
# Multi-arch build (linux/amd64 + linux/arm64):
#   docker buildx build --platform linux/amd64,linux/arm64 -t lyfie/papyra:latest --push .

# ─── Stage 1: Node — build frontend ──────────────────────────────────────────
FROM --platform=$BUILDPLATFORM node:22-alpine AS frontend

RUN corepack enable && corepack prepare pnpm@11.5.1 --activate

WORKDIR /build

# Copy manifests first for layer-cache efficiency
COPY pnpm-workspace.yaml package.json pnpm-lock.yaml ./
COPY papyra.web/package.json papyra.web/

RUN pnpm install --frozen-lockfile

COPY papyra.web/ papyra.web/
# The sidebar shows this version; vite.config reads it at build time. A release is
# the VERSION file; a pipeline that builds anything else (the dev image) names the
# exact build with PAPYRA_BUILD_VERSION, e.g. 1.0.0-dev.abc1234.
COPY VERSION ./
ARG PAPYRA_BUILD_VERSION=""
ENV PAPYRA_BUILD_VERSION=$PAPYRA_BUILD_VERSION

RUN pnpm --filter ./papyra.web build

# ─── Stage 1b: Node — build the embedded collab engine ───────────────────────
# Live multi-user editing runs INSIDE this image: papyra.collab is bundled into a
# single dependency-free server.mjs that the API starts as a child process
# (Collab/CollabHost.cs). No second container, nothing to configure.
FROM --platform=$BUILDPLATFORM node:22-alpine AS collab

RUN corepack enable && corepack prepare pnpm@11.5.1 --activate

WORKDIR /build

COPY pnpm-workspace.yaml package.json pnpm-lock.yaml ./
COPY papyra.collab/package.json papyra.collab/

RUN pnpm install --frozen-lockfile --filter papyra-collab...

COPY papyra.collab/ papyra.collab/

# Bundle, then boot the bundle once (two scripted editors over a real
# WebSocket) so a broken engine fails the image build, not a user's install.
RUN pnpm --filter papyra-collab build && pnpm --filter papyra-collab selftest

# ─── Stage 2: .NET — restore ──────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-restore

WORKDIR /src

COPY papyra.api/ papyra.api/

RUN dotnet restore papyra.api/src/Papyra.Api/Papyra.Api.csproj

# ─── Stage 3: .NET — publish (inject SPA assets) ─────────────────────────────
FROM dotnet-restore AS dotnet-publish

# Embed frontend build into wwwroot so StaticFiles serves the SPA without a CDN.
# Vite's outDir is ../papyra.api/src/Papyra.Api/wwwroot (single-process local serve),
# so in this stage the assets land there — not in papyra.web/dist.
COPY --from=frontend /build/papyra.api/src/Papyra.Api/wwwroot papyra.api/src/Papyra.Api/wwwroot/

RUN dotnet publish papyra.api/src/Papyra.Api/Papyra.Api.csproj \
      -c Release \
      -o /app/publish \
      --no-restore \
 && rm -f /app/publish/runtimes/linux-*/libwhisper.so /app/publish/runtimes/linux-*/libggml*.so

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS whisper-target

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS whisper
RUN apk add --no-cache cmake ninja clang lld
COPY --from=whisper-target / /sysroot
RUN apk --root /sysroot --no-scripts add --no-cache musl-dev g++ linux-headers
ADD https://github.com/ggml-org/whisper.cpp.git#f24588a272ae8e23280d9c220536437164e6ed28 /src
RUN set -eu; \
    arch="$(cat /sysroot/etc/apk/arch)"; target="$arch-alpine-linux-musl"; \
    case "$arch" in x86_64) rid=linux-x64 ;; aarch64) rid=linux-arm64 ;; *) echo "No speech engine for $arch" >&2; exit 1 ;; esac; \
    build() { \
      out="/out/$1"; dir="/build/$1"; shift; \
      cmake -S /src -B "$dir" -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON \
        -DWHISPER_BUILD_EXAMPLES=OFF -DWHISPER_BUILD_TESTS=OFF -DGGML_NATIVE=OFF -DGGML_OPENMP=OFF -DGGML_CCACHE=OFF \
        -DCMAKE_BUILD_WITH_INSTALL_RPATH=ON '-DCMAKE_INSTALL_RPATH=$ORIGIN' \
        -DCMAKE_SYSTEM_NAME=Linux -DCMAKE_SYSTEM_PROCESSOR="$arch" -DCMAKE_SYSROOT=/sysroot \
        -DCMAKE_C_COMPILER=clang -DCMAKE_CXX_COMPILER=clang++ -DCMAKE_ASM_COMPILER=clang \
        -DCMAKE_C_COMPILER_TARGET="$target" -DCMAKE_CXX_COMPILER_TARGET="$target" -DCMAKE_ASM_COMPILER_TARGET="$target" \
        -DCMAKE_EXE_LINKER_FLAGS=-fuse-ld=lld -DCMAKE_SHARED_LINKER_FLAGS=-fuse-ld=lld -DCMAKE_MODULE_LINKER_FLAGS=-fuse-ld=lld "$@"; \
      cmake --build "$dir" --target whisper; \
      mkdir -p "$out"; \
      for lib in libwhisper.so:libwhisper.so:libwhisper.so.1 libggml.so:libggml-whisper.so:libggml.so.0 \
                 libggml-base.so:libggml-base-whisper.so:libggml-base.so.0 libggml-cpu.so:libggml-cpu-whisper.so:libggml-cpu.so.0; do \
        built="${lib%%:*}"; rest="${lib#*:}"; name="${rest%%:*}"; soname="${rest#*:}"; \
        cp -L "$(find "$dir" -name "$built" | head -n 1)" "$out/$name"; \
        ln -s "$name" "$out/$soname"; \
      done; \
    }; \
    build "$rid"; \
    if [ "$arch" = x86_64 ]; then \
      build noavx/linux-x64 -DGGML_AVX=OFF -DGGML_AVX2=OFF -DGGML_FMA=OFF -DGGML_F16C=OFF -DGGML_BMI2=OFF -DGGML_AVX_VNNI=OFF; \
    fi

# ─── Stage 4: Runtime ─────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime

# icu-libs: globalization; su-exec: drop privileges; shadow: usermod/groupmod realign;
# tzdata: IANA time zones, so TZ sets the server's zone and a person's chosen zone
# (Settings → Profile) resolves — without it every zone quietly reads as UTC.
# nodejs: runs the bundled collab engine (live editing) as a child of the API.
RUN apk upgrade --no-cache && apk add --no-cache icu-libs su-exec shadow tzdata nodejs
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

WORKDIR /app

COPY --from=dotnet-publish /app/publish ./
COPY --from=whisper /out/ ./runtimes/
COPY --from=collab /build/papyra.collab/dist/server.mjs ./collab/server.mjs
COPY entrypoint.sh /usr/local/bin/entrypoint.sh
RUN chmod +x /usr/local/bin/entrypoint.sh

# Point the API at the /data volume the entrypoint chowns. ASP.NET maps the
# __ delimiter to the "Papyra:DataDir" config key; plain PAPYRA_DATA_DIR would
# NOT bind, leaving the API on its <contentRoot>/data default (/app/data).
ENV ASPNETCORE_URLS="http://+:8080" \
    ASPNETCORE_ENVIRONMENT="Production" \
    Papyra__DataDir="/data" \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD wget -qO- http://localhost:8080/health || exit 1

VOLUME ["/data"]

ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
