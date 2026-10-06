FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Harness.Server/Harness.Server.csproj src/Harness.Server/
RUN dotnet restore src/Harness.Server/Harness.Server.csproj
COPY src/Harness.Server/ src/Harness.Server/
COPY src/Harness.CloakAdapter/bridge.mjs src/Harness.CloakAdapter/bridge.mjs
COPY src/Harness.CloakAdapter/voice-engine.mjs src/Harness.CloakAdapter/voice-engine.mjs
COPY src/Harness.CloakAdapter/keystore.mjs src/Harness.CloakAdapter/keystore.mjs
RUN dotnet publish src/Harness.Server/Harness.Server.csproj -c Release -o /app --no-restore

FROM node:24.20.0-bookworm-slim AS cloak-adapter
WORKDIR /cloak
COPY src/Harness.CloakAdapter/package.json src/Harness.CloakAdapter/package-lock.json ./
RUN npm ci --ignore-scripts \
    && npm cache clean --force
COPY src/Harness.CloakAdapter/bridge.mjs ./bridge.mjs
COPY src/Harness.CloakAdapter/voice-engine.mjs ./voice-engine.mjs
COPY src/Harness.CloakAdapter/keystore.mjs ./keystore.mjs

FROM node:24.20.0-bookworm-slim AS cloak-supervisor
RUN apt-get update \
    && apt-get install -y --no-install-recommends gcc libc6-dev \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.CloakAdapter/supervisor.c /tmp/harness-cloak-supervisor.c
RUN gcc -O2 -Wall -Wextra -Werror -static -s \
    -o /usr/local/bin/harness-cloak-supervisor /tmp/harness-cloak-supervisor.c

FROM node:24.20.0-bookworm-slim AS browser-tools
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/harness-browser/browsers
WORKDIR /opt/harness-browser
COPY src/Harness.BrowserRuntime/package.json src/Harness.BrowserRuntime/package-lock.json ./
RUN npm ci --ignore-scripts --omit=dev \
    && ./node_modules/.bin/esbuild --version \
    && ./node_modules/.bin/playwright install --no-shell chromium \
    && npm cache clean --force

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS codex
ARG CODEX_VERSION=0.149.0
ARG CODEX_ARCHIVE_SHA256=7368b2055ed02157fea2695bb9f5af3ee7b0e40c5a3bebc81dfc596704244cfd
ARG CODEX_HOST_ARCHIVE_SHA256=3600a45ac2b09fe3c995f4f49860131fea388b46c409c82a0266fc4d0342a04c
ARG CODEX_HOST_BINARY_SHA256=ba0f620a1d242a7555750e96c30c4c03b8b89ec0d4cff987e21bcd79fa18a363
ARG CODEX_BINARY_SHA256=bbc3341e44c9ead340ed9570c17be936e37870f570751a941699ffd04d672827
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl \
    && curl --fail --location --proto '=https' --tlsv1.2 \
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
        --output /tmp/codex-host.tar.gz \
        "https://github.com/openai/codex/releases/download/rust-v${CODEX_VERSION}/codex-code-mode-host-x86_64-unknown-linux-musl.tar.gz" \
    && echo "${CODEX_HOST_ARCHIVE_SHA256}  /tmp/codex-host.tar.gz" | sha256sum --check --strict \
    && tar --extract --gzip --file /tmp/codex-host.tar.gz --directory /tmp \
    && CODEX_HOST_BINARY=/tmp/codex-code-mode-host-x86_64-unknown-linux-musl \
    && echo "${CODEX_HOST_BINARY_SHA256}  ${CODEX_HOST_BINARY}" | sha256sum --check --strict \
    && install -m 0755 "$CODEX_HOST_BINARY" /usr/local/bin/codex-code-mode-host \
    && /usr/local/bin/codex-code-mode-host --help \
    && rm -rf /tmp/codex.tar.gz /tmp/codex-host.tar.gz "$CODEX_BINARY" "$CODEX_HOST_BINARY" /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS language-tools
ARG RUST_VERSION=1.98.1
ARG RUST_SHA256=5326b36c53de11d148c8f8dab6553a3d1006c2cfd32123683073fad3c302605b
ARG GO_VERSION=1.27.1
ARG GO_SHA256=63d339f0da5ab53635a56f2490a7984dfe12dfcff22ad749f63edaf590168445
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl xz-utils \
    && mkdir /tmp/rust \
    && curl --fail --location --proto '=https' --tlsv1.2 --connect-timeout 10 --max-time 300 --output /tmp/rust.tar.xz \
        "https://static.rust-lang.org/dist/rust-${RUST_VERSION}-x86_64-unknown-linux-gnu.tar.xz" \
    && echo "${RUST_SHA256}  /tmp/rust.tar.xz" | sha256sum --check --strict \
    && tar -xJf /tmp/rust.tar.xz --strip-components=1 -C /tmp/rust \
    && /tmp/rust/install.sh --prefix=/opt/harness-rust --disable-ldconfig \
        --components=rustc,cargo,rust-std-x86_64-unknown-linux-gnu,rustfmt-preview,clippy-preview \
    && curl --fail --location --proto '=https' --tlsv1.2 --connect-timeout 10 --max-time 300 --output /tmp/go.tar.gz \
        "https://go.dev/dl/go${GO_VERSION}.linux-amd64.tar.gz" \
    && echo "${GO_SHA256}  /tmp/go.tar.gz" | sha256sum --check --strict \
    && tar -xzf /tmp/go.tar.gz -C /opt \
    && /opt/harness-rust/bin/rustc --version && /opt/go/bin/go version

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS exec-runtime
WORKDIR /app
USER root
COPY --from=browser-tools /usr/local /usr/local
COPY --from=browser-tools /opt/harness-browser /opt/harness-browser
COPY --from=language-tools /opt/harness-rust /opt/harness-rust
COPY --from=language-tools /opt/go /opt/go
RUN apt-get update \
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
    && rm -rf /var/lib/apt/lists/*
# All system dependencies are installed above. This immutable, non-root runtime
# cannot support apt; remove its CLI rather than advertise a broken capability.
# The base image marks apt essential, so this build-only removal is explicit.
# Keep dpkg and installed dependencies; do not autoremove the toolchain.
RUN apt-get purge -y --allow-remove-essential apt \
    && hash -r \
    && for tool in apt apt-get apt-cache apt-config apt-mark apt-key; do \
        if command -v "$tool" >/dev/null 2>&1; then exit 1; fi; done \
    && dpkg --audit
COPY --chmod=0755 src/Harness.BrowserRuntime/playwright-cli /usr/local/bin/playwright-cli
COPY src/Harness.ExecLauncher/launcher.c /tmp/harness-exec-launcher.c
RUN gcc -O2 -Wall -Wextra -Werror -static -s \
        -o /app/harness-exec-launcher /tmp/harness-exec-launcher.c \
    && rm /tmp/harness-exec-launcher.c
RUN mkdir -p /workspaces /run/harness-exec \
    && for tool in cargo rustc rustdoc rustfmt cargo-fmt clippy-driver cargo-clippy; do \
        ln -s "/opt/harness-rust/bin/$tool" "/usr/local/bin/$tool"; done \
    && ln -s /opt/go/bin/go /usr/local/bin/go \
    && ln -s /opt/go/bin/gofmt /usr/local/bin/gofmt \
    && ln -s /opt/harness-browser/node_modules/.bin/esbuild /usr/local/bin/esbuild \
    && esbuild --version
COPY --from=build /app .
ENV HARNESS_EXEC_WORKSPACE_ROOT=/workspaces
ENV HARNESS_EXEC_RUNTIME_SOCKET=/run/harness-exec/runtime.sock
ENV HARNESS_EXEC_CONTROL_FILE=/run/harness-exec/token
ENV HARNESS_EXEC_LAUNCHER=/app/harness-exec-launcher
ENV HARNESS_EXEC_LOCALE=en_US.UTF-8
ENV HARNESS_EXEC_TIME_ZONE=America/Phoenix
USER $APP_UID
ENTRYPOINT ["dotnet", "Harness.Server.dll", "--harness-exec-runtime"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
USER root
RUN apt-get update \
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
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
COPY --from=codex /usr/local/bin/codex /usr/local/bin/codex
COPY --from=codex /usr/local/bin/codex-code-mode-host /usr/local/bin/codex-code-mode-host
COPY --from=cloak-adapter /usr/local/bin/node /usr/local/bin/node
COPY --from=cloak-adapter /cloak /app/CloakAdapter
COPY --from=cloak-supervisor /usr/local/bin/harness-cloak-supervisor /usr/local/bin/harness-cloak-supervisor
RUN mkdir -p /var/lib/harness/workspaces /var/lib/harness/codex /var/lib/harness/channels/cloak /var/lib/harness/web-search \
    && touch /var/lib/harness/web-search/.harness-volume \
    && chown -R $APP_UID:$APP_UID /var/lib/harness \
    && chmod 0700 /var/lib/harness/codex /var/lib/harness/channels/cloak /var/lib/harness/web-search
ENV CODEX_HOME=/var/lib/harness/codex
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Harness.Server.dll"]
