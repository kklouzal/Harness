FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /src
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.Server/Harness.Server.csproj src/Harness.Server/
COPY src/Harness.StorageContracts/Harness.StorageContracts.csproj src/Harness.StorageContracts/
RUN dotnet restore src/Harness.Server/Harness.Server.csproj -r linux-x64 -p:PublishReadyToRun=true
COPY src/Harness.Server/ src/Harness.Server/
COPY src/Harness.StorageContracts/ src/Harness.StorageContracts/
# libharness_bash.so comes from the glibc-matched bash-parser stage below.
# ReadyToRun: compiled for this platform beforehand, so the server is ready in 0.9 s instead of 1.4 and its first pages do
# not wait for the compiler; .NET still optimizes what runs often. ONNX Runtime adds its Windows libraries to every x64 build.
RUN dotnet publish src/Harness.Server/Harness.Server.csproj -c Release -r linux-x64 --self-contained false -o /app --no-restore \
    -p:PublishReadyToRun=true -p:HarnessBuildBashParser=false \
    && rm -f /app/onnxruntime.dll /app/onnxruntime_providers_shared.dll

# tree-sitter-bash for shell deny rules, compiled on the final image's base so the
# shared object links against the same glibc. Sources are pinned archives verified
# by size and SHA256 in scripts/build-bash-parser.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS bash-parser
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
COPY --chmod=0755 scripts/fetch-pinned-archive /src/scripts/fetch-pinned-archive
COPY --chmod=0755 scripts/build-bash-parser /src/scripts/build-bash-parser
COPY src/Harness.BashParser/harness_bash.c /src/src/Harness.BashParser/harness_bash.c
RUN --mount=type=cache,id=harness-bash-parser-archives,target=/var/cache/harness-bash-parser,sharing=locked \
    apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends ca-certificates curl gcc libc6-dev \
    && /src/scripts/build-bash-parser /opt/harness-bash-parser /var/cache/harness-bash-parser \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*

FROM node:24.24.0-bookworm-slim AS cloak-adapter
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG NPM_VERSION=12.2.3
WORKDIR /cloak
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && npm install --global --ignore-scripts --registry=https://registry.npmjs.org "npm@${NPM_VERSION}" \
    && test "$(npm --version)" = "${NPM_VERSION}"
COPY src/Harness.CloakAdapter/package.json src/Harness.CloakAdapter/package-lock.json ./
RUN npm ci --ignore-scripts \
    && npm cache clean --force \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.CloakAdapter/bridge.mjs ./bridge.mjs
COPY src/Harness.CloakAdapter/voice-engine.mjs ./voice-engine.mjs
COPY src/Harness.CloakAdapter/voice-context.mjs ./voice-context.mjs
COPY src/Harness.CloakAdapter/voice-receiver.mjs ./voice-receiver.mjs
COPY src/Harness.CloakAdapter/directory-discovery.mjs ./directory-discovery.mjs
COPY src/Harness.CloakAdapter/thread-recovery.mjs ./thread-recovery.mjs
COPY src/Harness.CloakAdapter/visible-names.mjs ./visible-names.mjs
COPY src/Harness.CloakAdapter/media-capture.mjs ./media-capture.mjs
COPY src/Harness.CloakAdapter/keystore.mjs ./keystore.mjs
COPY src/Harness.CloakAdapter/voice-music.mjs ./voice-music.mjs
COPY src/Harness.CloakAdapter/audio-source.mjs ./audio-source.mjs
COPY src/Harness.CloakAdapter/voice-turn.mjs ./voice-turn.mjs
COPY src/Harness.CloakAdapter/voice-turn-features.mjs ./voice-turn-features.mjs
COPY src/Harness.CloakAdapter/voice-turn-worker.mjs ./voice-turn-worker.mjs
COPY src/Harness.CloakAdapter/voice-turn-selftest.mjs ./voice-turn-selftest.mjs
COPY src/Harness.CloakAdapter/voice-turn-models/NOTICE.md ./voice-turn-models/NOTICE.md
# Pinned by revision and digest. Scores depend on these exact files and this exact runtime, so the
# build fails here if either moved; voice-turn-selftest.mjs below checks digests and scores.
# ADD from a URL defaults to 0600, which the unprivileged runtime user could not read.
ADD --chmod=0644 --checksum=sha256:ab8dc64b88713f90b571c15b714bd1330e6c883cad8763dacf65c9376dc539be \
    https://huggingface.co/pipecat-ai/smart-turn-v3/resolve/f766f81d3cfdf7737ac64aad813d91bbfd56bf93/smart-turn-v3.2-gpu.onnx \
    ./voice-turn-models/smart-turn-v3.2-gpu.onnx
ADD --chmod=0644 --checksum=sha256:1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3 \
    https://raw.githubusercontent.com/snakers4/silero-vad/v6.2.3/src/silero_vad/data/silero_vad.onnx \
    ./voice-turn-models/silero_vad.onnx
# Only this image's platform: the package ships every platform's native libraries (about 250 MB).
RUN find node_modules/onnxruntime-node/bin -mindepth 3 -maxdepth 3 -type d ! -path '*/linux/x64' -exec rm -rf {} + \
    && find node_modules/onnxruntime-node/bin -mindepth 2 -maxdepth 2 -type d ! -name linux -exec rm -rf {} + \
    && node voice-turn-selftest.mjs

FROM node:24.24.0-bookworm-slim AS cloak-supervisor
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends gcc libc6-dev \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.CloakAdapter/supervisor.c /tmp/harness-cloak-supervisor.c
RUN gcc -O2 -Wall -Wextra -Werror -static -s \
    -o /usr/local/bin/harness-cloak-supervisor /tmp/harness-cloak-supervisor.c

FROM node:24.24.0-bookworm-slim AS browser-tools
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG NPM_VERSION=12.2.3
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/harness-browser/browsers
WORKDIR /opt/harness-browser
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && npm install --global --ignore-scripts --registry=https://registry.npmjs.org "npm@${NPM_VERSION}" \
    && test "$(npm --version)" = "${NPM_VERSION}"
COPY src/Harness.BrowserRuntime/package.json src/Harness.BrowserRuntime/package-lock.json ./
COPY src/Harness.BrowserRuntime/owned-cli-client.cjs src/Harness.BrowserRuntime/write-cli-config.cjs ./
RUN npm ci --ignore-scripts --omit=dev \
    && ./node_modules/.bin/esbuild --version \
    && ./node_modules/.bin/playwright install --no-shell chromium \
    && node write-cli-config.cjs \
    && rm write-cli-config.cjs \
    && npm cache clean --force \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS codex
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG CODEX_VERSION=0.180.0
ARG CODEX_ARCHIVE_BYTES=127284127
ARG CODEX_ARCHIVE_SHA256=5e71d014a798f154f0bf569f7b3b580b6506ddc3981fadbe8c7947c9bb8ea008
ARG CODEX_HOST_ARCHIVE_BYTES=23152280
ARG CODEX_HOST_ARCHIVE_SHA256=2de8c46ca180946201e04e0ccbdadc595c859b95a4530310ae07b9e6a9636c98
ARG CODEX_HOST_BINARY_SHA256=9bfdaf2e6b076332cef23bc463e7546688400a5cb2ea9ccce45d31c0be907012
ARG CODEX_BINARY_SHA256=046cfe6da4cb02263537141873d63f8a7b457062aabc4a47d99a08c37ccec51b
ARG CODEX_BWRAP_ARCHIVE_BYTES=251445
ARG CODEX_BWRAP_ARCHIVE_SHA256=505798bc98cc19272b7b6cac10d298d16ca21f642514cb6fbfbdfd0f18b9e5a8
ARG CODEX_BWRAP_BINARY_SHA256=91a245ea678a7ae642f383a22576c3c476d0d6d3e2321a553f3ed8d4d487ed74
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends ca-certificates curl \
    && curl --fail --location --proto '=https' --tlsv1.2 \
        --connect-timeout 10 --max-time 300 --max-filesize "${CODEX_ARCHIVE_BYTES}" \
        --output /tmp/codex.tar.gz \
        "https://github.com/openai/codex/releases/download/rust-v${CODEX_VERSION}/codex-x86_64-unknown-linux-musl.tar.gz" \
    && echo "${CODEX_ARCHIVE_SHA256}  /tmp/codex.tar.gz" | sha256sum --check --strict \
    && tar --extract --gzip --file /tmp/codex.tar.gz --directory /tmp \
    && CODEX_BINARY=/tmp/codex-x86_64-unknown-linux-musl \
    && test -f "$CODEX_BINARY" \
    && echo "${CODEX_BINARY_SHA256}  ${CODEX_BINARY}" | sha256sum --check --strict \
    && install -m 0755 "$CODEX_BINARY" /usr/local/bin/codex \
    && test "$(/usr/local/bin/codex --version)" = "codex-cli ${CODEX_VERSION}" \
    && curl --fail --location --proto '=https' --tlsv1.2 \
        --connect-timeout 10 --max-time 300 --max-filesize "${CODEX_HOST_ARCHIVE_BYTES}" \
        --output /tmp/codex-host.tar.gz \
        "https://github.com/openai/codex/releases/download/rust-v${CODEX_VERSION}/codex-code-mode-host-x86_64-unknown-linux-musl.tar.gz" \
    && echo "${CODEX_HOST_ARCHIVE_SHA256}  /tmp/codex-host.tar.gz" | sha256sum --check --strict \
    && tar --extract --gzip --file /tmp/codex-host.tar.gz --directory /tmp \
    && CODEX_HOST_BINARY=/tmp/codex-code-mode-host-x86_64-unknown-linux-musl \
    && echo "${CODEX_HOST_BINARY_SHA256}  ${CODEX_HOST_BINARY}" | sha256sum --check --strict \
    && install -m 0755 "$CODEX_HOST_BINARY" /usr/local/bin/codex-code-mode-host \
    && /usr/local/bin/codex-code-mode-host --help \
    && curl --fail --location --proto '=https' --tlsv1.2 \
        --connect-timeout 10 --max-time 300 --max-filesize "${CODEX_BWRAP_ARCHIVE_BYTES}" \
        --output /tmp/codex-bwrap.tar.gz \
        "https://github.com/openai/codex/releases/download/rust-v${CODEX_VERSION}/bwrap-x86_64-unknown-linux-musl.tar.gz" \
    && echo "${CODEX_BWRAP_ARCHIVE_SHA256}  /tmp/codex-bwrap.tar.gz" | sha256sum --check --strict \
    && tar --extract --gzip --file /tmp/codex-bwrap.tar.gz --directory /tmp \
    && CODEX_BWRAP_BINARY=/tmp/bwrap-x86_64-unknown-linux-musl \
    && echo "${CODEX_BWRAP_BINARY_SHA256}  ${CODEX_BWRAP_BINARY}" | sha256sum --check --strict \
    && install -D -m 0755 "$CODEX_BWRAP_BINARY" /usr/local/bin/codex-resources/bwrap \
    && test "$(/usr/local/bin/codex-resources/bwrap --version)" = "bubblewrap built for Codex" \
    && rm -rf /tmp/codex.tar.gz /tmp/codex-host.tar.gz /tmp/codex-bwrap.tar.gz \
        "$CODEX_BINARY" "$CODEX_HOST_BINARY" "$CODEX_BWRAP_BINARY" \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS claude-code
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG CLAUDE_CODE_VERSION=2.1.358
ARG CLAUDE_CODE_ARCHIVE_BYTES=165747343
ARG CLAUDE_CODE_ARCHIVE_SHA256=2da49c7c61ec87f27789f9f2e0cbd40b39a1dffa156f10df74c3e674cd83368a
ARG CLAUDE_CODE_BINARY_SHA256=b4867406bbf4053e627d466a46dde08b509962e4f0cd240deefc08ed440617d5
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends ca-certificates curl \
    && curl --fail --location --proto '=https' --tlsv1.2 --connect-timeout 10 --max-time 300 \
        --max-filesize "${CLAUDE_CODE_ARCHIVE_BYTES}" \
        --output /tmp/claude-code.tgz \
        "https://registry.npmjs.org/@anthropic-ai/claude-code-linux-x64/-/claude-code-linux-x64-${CLAUDE_CODE_VERSION}.tgz" \
    && echo "${CLAUDE_CODE_ARCHIVE_SHA256}  /tmp/claude-code.tgz" | sha256sum --check --strict \
    && tar --extract --gzip --file /tmp/claude-code.tgz --directory /tmp \
    && echo "${CLAUDE_CODE_BINARY_SHA256}  /tmp/package/claude" | sha256sum --check --strict \
    && install -m 0755 /tmp/package/claude /usr/local/bin/claude \
    && test "$(/usr/local/bin/claude --version)" = "${CLAUDE_CODE_VERSION} (Claude Code)" \
    && harness-record-container-packages apt \
    && rm -rf /tmp/claude-code.tgz /tmp/package /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS language-tools
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
COPY --chmod=0755 scripts/fetch-pinned-archive /usr/local/bin/harness-fetch-pinned-archive
ARG RUST_VERSION=1.101.0
ARG RUST_RELEASE_DATE=2026-12-24
ARG RUST_ARCHIVE_BYTES=212464732
ARG RUST_SHA256=1ca5a637c974ee38f38baf6d2bc697d87dc9c221579982d00b44a179f67a8858
ARG GO_VERSION=1.27.5
ARG GO_ARCHIVE_BYTES=70771336
ARG GO_SHA256=174b28eaedab04ef98bf14ee72d24122d14f66fcde618c76028b61d9f88fff91
RUN --mount=type=cache,id=harness-language-archives,target=/var/cache/harness-language-archives,sharing=locked \
    apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs && apt-get install -y --no-install-recommends ca-certificates curl xz-utils \
    && mkdir /tmp/rust \
    && harness-fetch-pinned-archive \
        "https://static.rust-lang.org/dist/${RUST_RELEASE_DATE}/rust-${RUST_VERSION}-x86_64-unknown-linux-gnu.tar.xz" \
        "${RUST_ARCHIVE_BYTES}" "${RUST_SHA256}" /var/cache/harness-language-archives/rust.tar.xz 900 \
    && tar -xJf /var/cache/harness-language-archives/rust.tar.xz --strip-components=1 -C /tmp/rust \
    && /tmp/rust/install.sh --prefix=/opt/harness-rust --disable-ldconfig \
        --components=rustc,cargo,rust-std-x86_64-unknown-linux-gnu,rustfmt-preview,clippy-preview,rust-analyzer-preview \
    && harness-fetch-pinned-archive "https://go.dev/dl/go${GO_VERSION}.linux-amd64.tar.gz" \
        "${GO_ARCHIVE_BYTES}" "${GO_SHA256}" /var/cache/harness-language-archives/go.tar.gz \
    && tar -xzf /var/cache/harness-language-archives/go.tar.gz -C /opt \
    && /opt/harness-rust/bin/rustc --version && /opt/harness-rust/bin/rust-analyzer --version && /opt/go/bin/go version \
    && harness-record-container-packages apt \
    && rm -rf /tmp/rust /var/lib/apt/lists/*
# gopls (the go language pack's server) has no official prebuilt binary; it is built here from the
# pinned module version with the pinned Go toolchain. Every module is verified against the Go
# checksum database (sum.golang.org) and the go.sum of gopls itself; the module list with hashes is
# recorded in the package audit.
ARG GOPLS_VERSION=v0.25.0
RUN --mount=type=cache,id=harness-go-modules,target=/root/go/pkg/mod,sharing=locked \
    GOTOOLCHAIN=local GOFLAGS=-trimpath GOPROXY=https://proxy.golang.org GOSUMDB=sum.golang.org GONOSUMDB= GOINSECURE= \
        GOPRIVATE= CGO_ENABLED=0 GOBIN=/opt/harness-go-tools/bin \
        /opt/go/bin/go install "golang.org/x/tools/gopls@${GOPLS_VERSION}" \
    && test "$(/opt/harness-go-tools/bin/gopls version | head -1)" = "golang.org/x/tools/gopls ${GOPLS_VERSION}" \
    && /opt/go/bin/go version -m /opt/harness-go-tools/bin/gopls > /usr/share/harness/package-audit/gopls-modules.txt \
    && rm -rf /root/.cache/go-build

# yt-dlp downloads the audio of "@bot /play <YouTube link>" (Cloak voice music). The onedir
# release bundles Python and the YouTube challenge solver scripts unpacked, so a run extracts
# nothing into the server's memory-backed /tmp; the bridge's Node is its JavaScript runtime.
# YouTube changes break old extractors, so this pin is bumped when /play downloads fail.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS yt-dlp
COPY --chmod=0755 scripts/fetch-pinned-archive /usr/local/bin/harness-fetch-pinned-archive
ARG YT_DLP_VERSION=2026.12.12
ARG YT_DLP_ARCHIVE_BYTES=41508826
ARG YT_DLP_ARCHIVE_SHA256=37490532c844b62736f0625b355ef7af7f9006ffc7a7fcb51a4a0edd07294367
RUN --mount=type=cache,id=harness-yt-dlp,target=/var/cache/harness-yt-dlp,sharing=locked \
    apt-get -o APT::Update::Error-Mode=any update \
    && apt-get install -y --no-install-recommends ca-certificates curl unzip \
    && harness-fetch-pinned-archive \
        "https://github.com/yt-dlp/yt-dlp/releases/download/${YT_DLP_VERSION}/yt-dlp_linux.zip" \
        "${YT_DLP_ARCHIVE_BYTES}" "${YT_DLP_ARCHIVE_SHA256}" /var/cache/harness-yt-dlp/yt-dlp_linux.zip \
    && unzip -q /var/cache/harness-yt-dlp/yt-dlp_linux.zip -d /opt/yt-dlp \
    && chmod 0755 /opt/yt-dlp/yt-dlp_linux \
    && test "$(/opt/yt-dlp/yt-dlp_linux --version)" = "${YT_DLP_VERSION}" \
    && rm -rf /var/lib/apt/lists/*

# Blender for agents' commands: 3D models and renders without a display (docs/execution.md#creative-tools). The official
# build brings its own Python and libraries; exec-runtime has the system libraries it needs. download.blender.org answers
# 403 to some GitHub Actions runners (2026-12-29), so a mirror can serve the same pinned bytes.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS blender
COPY --chmod=0755 scripts/fetch-pinned-archive /usr/local/bin/harness-fetch-pinned-archive
ARG BLENDER_VERSION=5.2.6
ARG BLENDER_ARCHIVE_BYTES=384196244
ARG BLENDER_ARCHIVE_SHA256=cb46b4a3f2cb033e4a1813d024ca5b184bd8738194e5aca8e6d313cd8a4cde4e
RUN --mount=type=cache,id=harness-blender,target=/var/cache/harness-blender,sharing=locked \
    apt-get -o APT::Update::Error-Mode=any update \
    && apt-get install -y --no-install-recommends ca-certificates curl xz-utils \
    && archive="release/Blender${BLENDER_VERSION%.*}/blender-${BLENDER_VERSION}-linux-x64.tar.xz" \
    && fetch() { harness-fetch-pinned-archive "$1/$archive" "${BLENDER_ARCHIVE_BYTES}" "${BLENDER_ARCHIVE_SHA256}" /var/cache/harness-blender/blender.tar.xz; } \
    && { fetch https://download.blender.org || fetch https://mirrors.ocf.berkeley.edu/blender; } \
    && mkdir /opt/blender \
    && tar -xJf /var/cache/harness-blender/blender.tar.xz -C /opt/blender --strip-components=1 --no-same-owner \
    && rm -rf /var/lib/apt/lists/*

# Native companion payloads (docs/companion.md#payloads), baked into the image so Harness serves its
# own companions with no packaging host. The toolchain matches src/Harness.Companion/rust-toolchain.toml.
# Windows is cross-compiled. Linux builds on the older of the distributions it supports, whose C library
# and PipeWire the others can run, with the same Rust copied in, so no separate download happens.
FROM rust:1.101.0-slim-bookworm@sha256:caa025454039d15b7ee1b7b546feda744fd691614fb9a9299c92b33459e0d7de AS companion-toolchain
ARG COMPANION_RUST_VERSION=1.101.0
ENV CARGO_HOME=/usr/local/cargo CARGO_NET_RETRY=5 RUSTUP_TOOLCHAIN=1.101.0
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get install -y --no-install-recommends gcc libc6-dev nasm gcc-mingw-w64-x86-64 g++-mingw-w64-x86-64 \
    && rustup target add x86_64-pc-windows-gnu \
    && test "$(rustc --version | cut -d' ' -f2)" = "${COMPANION_RUST_VERSION}" \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src/Harness.Companion
COPY src/Harness.Companion/rust-toolchain.toml src/Harness.Companion/Cargo.toml src/Harness.Companion/Cargo.lock ./
COPY src/Harness.Companion/crates ./crates
COPY src/Harness.Companion/protocol ./protocol
RUN grep -Fqx "channel = \"${COMPANION_RUST_VERSION}\"" rust-toolchain.toml

FROM ubuntu:26.04@sha256:a8417def3fc37c2d8cf513fe69ef871d415a45a27847779fae461c5047710edd AS companion-linux
ENV CARGO_HOME=/usr/local/cargo CARGO_NET_RETRY=5 RUSTUP_HOME=/usr/local/rustup RUSTUP_TOOLCHAIN=1.101.0 PATH=/usr/local/cargo/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get install -y --no-install-recommends ca-certificates gcc g++ libc6-dev nasm pkg-config clang libclang-dev libpipewire-0.3-dev libspa-0.2-dev \
    && rm -rf /var/lib/apt/lists/*
COPY --from=companion-toolchain /usr/local/rustup /usr/local/rustup
COPY --from=companion-toolchain /usr/local/cargo /usr/local/cargo
COPY --from=companion-toolchain /src/Harness.Companion /src/Harness.Companion
WORKDIR /src/Harness.Companion
RUN --mount=type=cache,id=harness-companion-cargo,target=/usr/local/cargo/registry,sharing=locked \
    cargo build --release --locked --target x86_64-unknown-linux-gnu -p harness-companion \
    && install -D -m 0755 target/x86_64-unknown-linux-gnu/release/harness-companion /out/harness-companion

FROM companion-toolchain AS companion-windows
RUN --mount=type=cache,id=harness-companion-cargo,target=/usr/local/cargo/registry,sharing=locked \
    cargo build --release --locked --target x86_64-pc-windows-gnu -p harness-companion \
    && install -D -m 0755 target/x86_64-pc-windows-gnu/release/harness-companion.exe /out/harness-companion.exe

FROM companion-toolchain AS companion-payloads
COPY --from=companion-linux /out/harness-companion /tmp/harness-companion
COPY --from=companion-windows /out/harness-companion.exe /tmp/harness-companion.exe
COPY --chmod=0755 scripts/build-companion-payload-manifest /usr/local/bin/build-companion-payload-manifest
RUN build-companion-payload-manifest /src/Harness.Companion /tmp/harness-companion /tmp/harness-companion.exe /opt/harness/companion

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS exec-runtime
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /app
USER root
COPY --from=browser-tools /usr/local /usr/local
COPY --from=browser-tools /opt/harness-browser /opt/harness-browser
# Node's vendor Yarn shims point outside the copied /usr/local tree.
RUN test -L /usr/local/bin/yarn && test ! -e /usr/local/bin/yarn \
    && test -L /usr/local/bin/yarnpkg && test ! -e /usr/local/bin/yarnpkg \
    && rm /usr/local/bin/yarn /usr/local/bin/yarnpkg
COPY --from=language-tools /opt/harness-rust /opt/harness-rust
COPY --from=language-tools /opt/go /opt/go
COPY --from=language-tools /opt/harness-go-tools /opt/harness-go-tools
COPY --from=blender /opt/blender /opt/blender
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        bash \
        build-essential \
        ca-certificates \
        ccache \
        cmake \
        curl \
        dnsutils \
        default-jdk-headless \
        ffmpeg \
        fd-find \
        file \
        fonts-dejavu \
        fonts-inter \
        fonts-lato \
        fonts-montserrat \
        fonts-noto-core \
        fonts-open-sans \
        fonts-roboto \
        fzf \
        gdb \
        gdbserver \
        gh \
        gifsicle \
        git \
        git-lfs \
        graphviz \
        imagemagick \
        inkscape \
        iproute2 \
        jpegoptim \
        jq \
        less \
        libavif-bin \
        libegl-mesa0 \
        libegl1 \
        libimage-exiftool-perl \
        librsvg2-bin \
        locales \
        lsof \
        netcat-openbsd \
        openssh-client \
        optipng \
        patch \
        pkg-config \
        pngquant \
        poppler-utils \
        potrace \
        procps \
        python3 \
        python3-numpy \
        python3-opencv \
        python3-pil \
        python3-venv \
        ripgrep \
        rsync \
        sqlite3 \
        strace \
        tmux \
        tzdata \
        tree \
        unzip \
        valgrind \
        webp \
        wget \
        xxd \
        xz-utils \
        zip \
        zstd \
    && /opt/harness-browser/node_modules/.bin/playwright install-deps chromium \
    && locale-gen en_US.UTF-8 \
    && ln -s /usr/bin/fdfind /usr/local/bin/fd \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
# All system dependencies are installed above. This immutable, non-root runtime
# cannot support apt; remove its CLI rather than advertise a broken capability.
# The base image marks apt essential, so this build-only removal is explicit.
# Keep dpkg and installed dependencies; do not autoremove the toolchain.
RUN apt-get purge -y --allow-remove-essential apt \
    && hash -r \
    && for tool in apt apt-get apt-cache apt-config apt-mark apt-key; do \
        if command -v "$tool" >/dev/null 2>&1; then exit 1; fi; done \
    && dpkg --audit \
    && dpkg-query -W '-f=${binary:Package}\t${Version}\t${Architecture}\t${db:Status-Abbrev}\t${Status}\n' \
        > /usr/share/harness/package-audit/final-dpkg-query.txt
COPY --chmod=0755 src/Harness.BrowserRuntime/playwright-cli /usr/local/bin/playwright-cli
COPY src/Harness.ExecLauncher/launcher.c /tmp/harness-exec-launcher.c
COPY src/Harness.ExecLauncher/playwright-owner.h /tmp/playwright-owner.h
COPY src/Harness.ExecLauncher/playwright-owner-protocol.h /tmp/playwright-owner-protocol.h
RUN gcc -O2 -Wall -Wextra -Werror -static -s \
        -o /app/harness-exec-launcher /tmp/harness-exec-launcher.c \
    && rm /tmp/harness-exec-launcher.c /tmp/playwright-owner.h /tmp/playwright-owner-protocol.h
RUN mkdir -p /workspaces /run/harness-exec \
    && for tool in cargo rustc rustdoc rustfmt cargo-fmt clippy-driver cargo-clippy; do \
        ln -s "/opt/harness-rust/bin/$tool" "/usr/local/bin/$tool"; done \
    && ln -s /opt/go/bin/go /usr/local/bin/go \
    && ln -s /opt/go/bin/gofmt /usr/local/bin/gofmt \
    && ln -s /opt/harness-browser/node_modules/.bin/esbuild /usr/local/bin/esbuild \
    && ln -s /opt/blender/blender /usr/local/bin/blender \
    && esbuild --version && blender --background --version && python3 -c 'import cv2, numpy, PIL'
COPY --from=build /app .
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/sdk
COPY --from=browser-tools /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/browser-tools
COPY --from=language-tools /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/language-tools
ENV HARNESS_EXEC_LAUNCHER=/app/harness-exec-launcher
ENV HARNESS_EXEC_LOCALE=en_US.UTF-8
ENV HARNESS_EXEC_TIME_ZONE=America/Phoenix
# The runtime listens only on its Unix socket. Kestrel already ignores the base image's
# HTTP port beside that explicit endpoint; clearing it removes the startup override warning.
ENV ASPNETCORE_HTTP_PORTS=
USER $APP_UID
# No diagnostics socket: Landlock does not cover connect(), /proc/net/unix names the socket, and a sandboxed command that reaches it
# can attach a profiler to this PID 1, which holds the control token (measured in staging: it answered from inside the sandbox).
ENV DOTNET_EnableDiagnostics=0
ENTRYPOINT ["dotnet", "Harness.Server.dll", "--harness-exec-runtime"]

# One owner's native-provider worker: the published server and the pinned native CLIs, and none of the toolchains,
# Cloak, yt-dlp or companion payloads. It holds that owner's provider credentials and never runs a user's commands.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS native-worker
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /app
USER root
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends \
        bash \
        ca-certificates \
        curl \
        libgssapi-krb5-2 \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/sdk
COPY --from=codex /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/codex
COPY --from=claude-code /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/claude-code
COPY --from=codex /usr/local/bin/codex /usr/local/bin/codex
COPY --from=codex /usr/local/bin/codex-code-mode-host /usr/local/bin/codex-code-mode-host
COPY --from=codex /usr/local/bin/codex-resources /usr/local/bin/codex-resources
COPY --from=claude-code /usr/local/bin/claude /usr/local/bin/claude
RUN mkdir -p /run/harness-native /var/lib/harness/native
# Listens only on its Unix socket, like the execution runtime.
ENV ASPNETCORE_HTTP_PORTS=
USER $APP_UID
# As in exec-runtime: the CLIs share this container with the worker that holds the control token.
ENV DOTNET_EnableDiagnostics=0
ENTRYPOINT ["dotnet", "Harness.Server.dll", "--harness-native-worker"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS source-snapshot
# The feedback curator's read-only copy of Harness's own source (docs/design/feedback.md section 7.3): the text files of
# the server, the web client, the Cloak adapter and the documentation, as built. The commit comes from git archive, which
# writes it into source-commit (export-subst in .gitattributes); a build from a working tree records none.
COPY src/Harness.Server/ /snapshot/src/Harness.Server/
COPY web/src/ /snapshot/web/src/
COPY src/Harness.CloakAdapter/ /snapshot/src/Harness.CloakAdapter/
COPY docs/ /snapshot/docs/
RUN cd /snapshot \
    && commit="$(tr -d '[:space:]' < src/Harness.Server/Feedback/source-commit)" \
    && rm src/Harness.Server/Feedback/source-commit \
    && find . -type d -name node_modules -prune -exec rm -rf {} + \
    && find . -type f ! \( -name '*.cs' -o -name '*.csproj' -o -name '*.json' -o -name '*.ts' -o -name '*.tsx' -o -name '*.css' \
        -o -name '*.mjs' -o -name '*.js' -o -name '*.cjs' -o -name '*.md' -o -name '*.c' -o -name '*.h' -o -name '*.html' \
        -o -name '*.sql' -o -name '*.yaml' -o -name '*.yml' -o -name '*.txt' -o -name '*.sh' -o -name 'Dockerfile' \) -delete \
    && find . -type f -size +2M -delete \
    && find . -type l -delete \
    && case "$commit" in ([0-9a-f]*) [ "${#commit}" -eq 40 ] || commit= ;; (*) commit= ;; esac \
    && printf 'commit=%s\nfiles=%s\n' "$commit" "$(find . -type f | wc -l)" > .harness-source-snapshot \
    && chmod -R a=rX /snapshot

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS deploy-bundle
# What a single-machine install applies (deploy/k3s/harness): the generic manifests and the installer, never a site's own
# overlay. COMMIT is the commit git archive writes into source-commit and RELEASE its first 12 characters, the release;
# a build from a working tree carries none, so the installer refuses it. COMMITTED_AT orders releases for its upgrades.
COPY deploy/kubernetes/base/ /bundle/kubernetes/base/
COPY deploy/kubernetes/components/ /bundle/kubernetes/components/
COPY deploy/k3s/ /bundle/k3s/
COPY scripts/restore-fence.sql scripts/companion-restore-reset.sql /bundle/restore/
COPY deploy/committed-at /tmp/committed-at
COPY src/Harness.Server/Feedback/source-commit /tmp/source-commit
RUN commit="$(tr -d '[:space:]' < /tmp/source-commit)" \
    && case "$commit" in ([0-9a-f]*) [ "${#commit}" -eq 40 ] && printf '%s\n' "$commit" > /bundle/COMMIT \
        && printf '%s\n' "${commit%"${commit#????????????}"}" > /bundle/RELEASE ;; esac \
    && at="$(tr -d '[:space:]' < /tmp/committed-at)" \
    && case "$at" in (*[!0-9]*|'') ;; (*) printf '%s\n' "$at" > /bundle/COMMITTED_AT ;; esac \
    && chmod -R a=rX /bundle && chmod a+x /bundle/k3s/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS esphome-adapter
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
COPY src/Harness.EsphomeAdapter/requirements.txt /tmp/esphome-requirements.txt
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends ca-certificates python3-venv \
    && python3 -m venv /opt/harness-esphome \
    && /opt/harness-esphome/bin/python -m pip install --no-cache-dir --require-hashes --only-binary=:all: -r /tmp/esphome-requirements.txt \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.EsphomeAdapter/bridge.py /opt/harness-esphome/bridge.py

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS final
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /app
USER root
# Only what the server process itself runs: bash for the permission initializer, ffmpeg/ffprobe for video media,
# git for upstream fetch and push, and GSSAPI for Npgsql. Agent commands run in owner Pods (exec-runtime).
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends \
        bash \
        ffmpeg \
        git \
        libgssapi-krb5-2 \
        python3 \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
COPY --from=bash-parser /opt/harness-bash-parser/libharness_bash.so /app/libharness_bash.so
# The pinned Sidechat continuation model uses the server's existing ONNX Runtime CPU provider.
# Create the directories before ADD applies its file mode.
RUN install -d -m 0755 /app/SidechatModel /app/SidechatFirstContactModel
ADD --chmod=0644 --checksum=sha256:2d5f6336d8f712745d038a7915d38f324605da2a83345d9da34ad11ccacc7710 \
    https://huggingface.co/pipecat-ai/sidechat/resolve/06f691ec63b3a4b6a522116d555156ac81e2e31f/agent-1x/config.json \
    /app/SidechatModel/config.json
ADD --chmod=0644 --checksum=sha256:b1b49b618e5f744727808c8f0bed87f7d185452d4095669bbb6d6f915729afcb \
    https://huggingface.co/pipecat-ai/sidechat/resolve/06f691ec63b3a4b6a522116d555156ac81e2e31f/agent-1x/context-int8.onnx \
    /app/SidechatModel/context-int8.onnx
ADD --chmod=0644 --checksum=sha256:2214091259048019a78772021cfee849f57c305499db9162e1f70e9d49919635 \
    https://huggingface.co/pipecat-ai/sidechat/resolve/06f691ec63b3a4b6a522116d555156ac81e2e31f/agent-1x/line-int8.onnx \
    /app/SidechatModel/line-int8.onnx
ADD --chmod=0644 --checksum=sha256:6c8aaa9a542084f2457eab775d4eeb51f92a70c0fd9de28d5edb0ddec3c08d30 \
    https://huggingface.co/pipecat-ai/sidechat/resolve/06f691ec63b3a4b6a522116d555156ac81e2e31f/agent-1x/tokenizer.json \
    /app/SidechatModel/tokenizer.json
ADD --chmod=0644 --checksum=sha256:69c6f10a6e1dc1d2a01ad69e6ca73ee2fa5cc6e32f0bbb9b043af0d25b5387d7 \
    https://huggingface.co/pipecat-ai/sidechat/resolve/06f691ec63b3a4b6a522116d555156ac81e2e31f/README.md \
    /app/SidechatModel/MODEL-CARD.md
ADD --chmod=0644 --checksum=sha256:e31a733ecb79cbffafd5474e964e5eca15e0a0876a42b1d7253b51b198eb61aa \
    https://raw.githubusercontent.com/pipecat-ai/pipecat/90dbf0dfacefcd9f5f7778402e4239bc5adcd538/LICENSE \
    /app/SidechatModel/LICENSE
# The scoped first-contact model is a small, quantized MiniLM cross-encoder on the same CPU runtime.
ADD --chmod=0644 --checksum=sha256:c80a8b34256ea453093d612e3ac48d3d965a0c0a48c7906709af8b8e28461bf9 \
    https://huggingface.co/cross-encoder/ms-marco-MiniLM-L6-v2/resolve/233902d25c440f23af6f7d6e94d2946bac0bee0a/onnx/model_quint8_avx2.onnx \
    /app/SidechatFirstContactModel/model_quint8_avx2.onnx
ADD --chmod=0644 --checksum=sha256:07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3 \
    https://huggingface.co/cross-encoder/ms-marco-MiniLM-L6-v2/resolve/233902d25c440f23af6f7d6e94d2946bac0bee0a/vocab.txt \
    /app/SidechatFirstContactModel/vocab.txt
ADD --chmod=0644 --checksum=sha256:7c0ec39941d0d1d766ccde671f592971d82fe45b7eea550a80d1ea864ebc3baa \
    https://huggingface.co/cross-encoder/ms-marco-MiniLM-L6-v2/resolve/233902d25c440f23af6f7d6e94d2946bac0bee0a/README.md \
    /app/SidechatFirstContactModel/MODEL-CARD.md
ADD --chmod=0644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 \
    https://www.apache.org/licenses/LICENSE-2.0.txt \
    /app/SidechatFirstContactModel/LICENSE
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/sdk
COPY --from=bash-parser /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/bash-parser
COPY --from=cloak-adapter /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/cloak-adapter
COPY --from=cloak-supervisor /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/cloak-supervisor
COPY --from=cloak-adapter /usr/local/bin/node /usr/local/bin/node
COPY --from=cloak-adapter /cloak /app/CloakAdapter
COPY --from=cloak-supervisor /usr/local/bin/harness-cloak-supervisor /usr/local/bin/harness-cloak-supervisor
COPY --from=esphome-adapter /opt/harness-esphome /opt/harness-esphome
COPY --from=esphome-adapter /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/esphome-adapter
COPY --from=yt-dlp /opt/yt-dlp /opt/yt-dlp
COPY --from=companion-payloads /opt/harness/companion /opt/harness/companion
COPY --from=source-snapshot /snapshot /usr/share/harness/source
COPY --from=deploy-bundle /bundle /app/deploy
RUN ln -s /opt/yt-dlp/yt-dlp_linux /usr/local/bin/yt-dlp \
    && mkdir -p /var/lib/harness/workspaces /var/lib/harness/channels/cloak /var/lib/harness/web-search \
    && touch /var/lib/harness/web-search/.harness-volume \
    && chown -R $APP_UID:$APP_UID /var/lib/harness \
    && chmod 0700 /var/lib/harness/channels/cloak /var/lib/harness/web-search
USER $APP_UID
# The base image's ASPNETCORE_HTTP_PORTS=8080 is the server's listener.
EXPOSE 8080
# The packaged Linux ONNX Runtime reads its process-lifetime opt-out before native initialization.
ENV ORT_DISABLE_TELEMETRY=1
ENTRYPOINT ["dotnet", "Harness.Server.dll"]
