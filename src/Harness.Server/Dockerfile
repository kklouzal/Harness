FROM mcr.microsoft.com/dotnet/sdk:10.0.403 AS build
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /src
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.Server/Harness.Server.csproj src/Harness.Server/
COPY src/Harness.StorageContracts/Harness.StorageContracts.csproj src/Harness.StorageContracts/
RUN dotnet restore src/Harness.Server/Harness.Server.csproj
COPY src/Harness.Server/ src/Harness.Server/
COPY src/Harness.StorageContracts/ src/Harness.StorageContracts/
COPY src/Harness.CloakAdapter/bridge.mjs src/Harness.CloakAdapter/bridge.mjs
COPY src/Harness.CloakAdapter/voice-engine.mjs src/Harness.CloakAdapter/voice-engine.mjs
COPY src/Harness.CloakAdapter/voice-context.mjs src/Harness.CloakAdapter/voice-context.mjs
COPY src/Harness.CloakAdapter/voice-receiver.mjs src/Harness.CloakAdapter/voice-receiver.mjs
COPY src/Harness.CloakAdapter/directory-discovery.mjs src/Harness.CloakAdapter/directory-discovery.mjs
COPY src/Harness.CloakAdapter/thread-recovery.mjs src/Harness.CloakAdapter/thread-recovery.mjs
COPY src/Harness.CloakAdapter/media-capture.mjs src/Harness.CloakAdapter/media-capture.mjs
COPY src/Harness.CloakAdapter/keystore.mjs src/Harness.CloakAdapter/keystore.mjs
# libharness_bash.so comes from the glibc-matched bash-parser stage below.
RUN dotnet publish src/Harness.Server/Harness.Server.csproj -c Release -o /app --no-restore \
    -p:HarnessBuildBashParser=false

# tree-sitter-bash for shell deny rules, compiled on the final image's base so the
# shared object links against the same glibc. Sources are pinned archives verified
# by size and SHA256 in scripts/build-bash-parser.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS bash-parser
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

FROM node:24.21.0-bookworm-slim AS cloak-adapter
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG NPM_VERSION=12.2.0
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
COPY src/Harness.CloakAdapter/media-capture.mjs ./media-capture.mjs
COPY src/Harness.CloakAdapter/keystore.mjs ./keystore.mjs

FROM node:24.21.0-bookworm-slim AS cloak-supervisor
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends gcc libc6-dev \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.CloakAdapter/supervisor.c /tmp/harness-cloak-supervisor.c
RUN gcc -O2 -Wall -Wextra -Werror -static -s \
    -o /usr/local/bin/harness-cloak-supervisor /tmp/harness-cloak-supervisor.c

FROM node:24.21.0-bookworm-slim AS browser-tools
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG NPM_VERSION=12.2.0
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/harness-browser/browsers
WORKDIR /opt/harness-browser
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && npm install --global --ignore-scripts --registry=https://registry.npmjs.org "npm@${NPM_VERSION}" \
    && test "$(npm --version)" = "${NPM_VERSION}"
COPY src/Harness.BrowserRuntime/package.json src/Harness.BrowserRuntime/package-lock.json ./
COPY src/Harness.BrowserRuntime/owned-cli-client.cjs ./owned-cli-client.cjs
RUN npm ci --ignore-scripts --omit=dev \
    && ./node_modules/.bin/esbuild --version \
    && ./node_modules/.bin/playwright install --no-shell chromium \
    && npm cache clean --force \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS codex
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG CODEX_VERSION=0.162.1
ARG CODEX_ARCHIVE_BYTES=111350218
ARG CODEX_ARCHIVE_SHA256=86f268d81b898f3e144c5ecff2ad2fda2c5802e042d6195b72538fe0fa125057
ARG CODEX_HOST_ARCHIVE_BYTES=27500770
ARG CODEX_HOST_ARCHIVE_SHA256=458239ea45c1fc508d89695f180ab352f2834709a8a46929a4466f4f04399ada
ARG CODEX_HOST_BINARY_SHA256=ec71830690a7c0024916ee0c99fbdc635bc6e747ff665ea4f03a8389bbcb6b30
ARG CODEX_BINARY_SHA256=628e35487d888a28f0427fc37501da529dd3d81fcbad7a2c3421c1e8670d92e1
ARG CODEX_BWRAP_ARCHIVE_BYTES=261612
ARG CODEX_BWRAP_ARCHIVE_SHA256=fa78980959466bd7a04643384c6293511f06a3140345c1237cfc75ccde7f3eea
ARG CODEX_BWRAP_BINARY_SHA256=01fb705f067bd5365b63d8ad2323a61c8d007733ca5e649437e086f3fb9935d8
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS claude-code
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG CLAUDE_CODE_VERSION=2.1.296
ARG CLAUDE_CODE_ARCHIVE_BYTES=114864541
ARG CLAUDE_CODE_ARCHIVE_SHA256=eef5a2e2b09a5e7d2ce784d1b3ba335ae7fc6c7f6256c802a0ebf2c21e4fd0e1
ARG CLAUDE_CODE_BINARY_SHA256=24972e3bc859fab2b46ed4c1e51f7d6130f06d3bd550811a114640de3370d0de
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS language-tools
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
COPY --chmod=0755 scripts/fetch-pinned-archive /usr/local/bin/harness-fetch-pinned-archive
ARG RUST_VERSION=1.99.0
ARG RUST_RELEASE_DATE=2026-10-01
ARG RUST_ARCHIVE_BYTES=210462232
ARG RUST_SHA256=891c6366d7100feda0bca4c03ce63f3c9ac827cbebbc283e7433061d42c6a376
ARG GO_VERSION=1.27.2
ARG GO_ARCHIVE_BYTES=70590635
ARG GO_SHA256=ecbadb99091a3f46e31f5f934b068b1864eafa7995211b39eaddf76996045fe5
RUN --mount=type=cache,id=harness-language-archives,target=/var/cache/harness-language-archives,sharing=locked \
    apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs && apt-get install -y --no-install-recommends ca-certificates curl xz-utils \
    && mkdir /tmp/rust \
    && harness-fetch-pinned-archive \
        "https://static.rust-lang.org/dist/${RUST_RELEASE_DATE}/rust-${RUST_VERSION}-x86_64-unknown-linux-gnu.tar.xz" \
        "${RUST_ARCHIVE_BYTES}" "${RUST_SHA256}" /var/cache/harness-language-archives/rust.tar.xz 900 \
    && tar -xJf /var/cache/harness-language-archives/rust.tar.xz --strip-components=1 -C /tmp/rust \
    && /tmp/rust/install.sh --prefix=/opt/harness-rust --disable-ldconfig \
        --components=rustc,cargo,rust-std-x86_64-unknown-linux-gnu,rustfmt-preview,clippy-preview \
    && harness-fetch-pinned-archive "https://go.dev/dl/go${GO_VERSION}.linux-amd64.tar.gz" \
        "${GO_ARCHIVE_BYTES}" "${GO_SHA256}" /var/cache/harness-language-archives/go.tar.gz \
    && tar -xzf /var/cache/harness-language-archives/go.tar.gz -C /opt \
    && /opt/harness-rust/bin/rustc --version && /opt/go/bin/go version \
    && harness-record-container-packages apt \
    && rm -rf /tmp/rust /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS exec-runtime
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
        fzf \
        gdb \
        gdbserver \
        gh \
        git \
        git-lfs \
        iproute2 \
        jq \
        less \
        locales \
        lsof \
        netcat-openbsd \
        openssh-client \
        patch \
        pkg-config \
        procps \
        python3 \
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
    && esbuild --version
COPY --from=build /app .
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/sdk
COPY --from=browser-tools /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/browser-tools
COPY --from=language-tools /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/language-tools
ENV HARNESS_EXEC_WORKSPACE_ROOT=/workspaces
ENV HARNESS_EXEC_RUNTIME_SOCKET=/run/harness-exec/runtime.sock
ENV HARNESS_EXEC_CONTROL_FILE=/run/harness-exec/token
ENV HARNESS_EXEC_LAUNCHER=/app/harness-exec-launcher
ENV HARNESS_EXEC_LOCALE=en_US.UTF-8
ENV HARNESS_EXEC_TIME_ZONE=America/Phoenix
USER $APP_UID
ENTRYPOINT ["dotnet", "Harness.Server.dll", "--harness-exec-runtime"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS final
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /app
USER root
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && apt-get install -y --no-install-recommends \
        bash \
        curl \
        fd-find \
        ffmpeg \
        file \
        git \
        jq \
        less \
        libgssapi-krb5-2 \
        openssh-client \
        ripgrep \
        tree \
        unzip \
        xz-utils \
        zip \
    && ln -s /usr/bin/fdfind /usr/local/bin/fd \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
COPY --from=bash-parser /opt/harness-bash-parser/libharness_bash.so /app/libharness_bash.so
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/sdk
COPY --from=bash-parser /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/bash-parser
COPY --from=cloak-adapter /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/cloak-adapter
COPY --from=cloak-supervisor /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/cloak-supervisor
COPY --from=codex /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/codex
COPY --from=claude-code /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/claude-code
COPY --from=codex /usr/local/bin/codex /usr/local/bin/codex
COPY --from=codex /usr/local/bin/codex-code-mode-host /usr/local/bin/codex-code-mode-host
COPY --from=codex /usr/local/bin/codex-resources /usr/local/bin/codex-resources
COPY --from=claude-code /usr/local/bin/claude /usr/local/bin/claude
COPY --from=cloak-adapter /usr/local/bin/node /usr/local/bin/node
COPY --from=cloak-adapter /cloak /app/CloakAdapter
COPY --from=cloak-supervisor /usr/local/bin/harness-cloak-supervisor /usr/local/bin/harness-cloak-supervisor
RUN mkdir -p /var/lib/harness/workspaces /var/lib/harness/codex /var/lib/harness/claude /var/lib/harness/channels/cloak /var/lib/harness/web-search \
    && touch /var/lib/harness/web-search/.harness-volume \
    && chown -R $APP_UID:$APP_UID /var/lib/harness \
    && chmod 0700 /var/lib/harness/codex /var/lib/harness/claude /var/lib/harness/channels/cloak /var/lib/harness/web-search
ENV CODEX_HOME=/var/lib/harness/codex
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Harness.Server.dll"]
