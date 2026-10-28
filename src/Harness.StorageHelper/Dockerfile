# Storage-mount helper image (docs/remote-storage.md): the only privileged Harness component.
# Build from the repository root:
#   docker build -f src/Harness.StorageHelper/Dockerfile -t harness-storage-helper:<tag> .
FROM mcr.microsoft.com/dotnet/sdk:10.0.403 AS build
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /src
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY src/Harness.StorageContracts/Harness.StorageContracts.csproj src/Harness.StorageContracts/
COPY src/Harness.StorageHelper/Harness.StorageHelper.csproj src/Harness.StorageHelper/
RUN dotnet restore src/Harness.StorageHelper/Harness.StorageHelper.csproj
COPY src/Harness.StorageContracts/ src/Harness.StorageContracts/
COPY src/Harness.StorageHelper/ src/Harness.StorageHelper/
RUN dotnet publish src/Harness.StorageHelper/Harness.StorageHelper.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS storage-helper
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
WORKDIR /app
USER root
# The node has no mount.nfs/mount.cifs (GAP report 4.8), so the helper ships them. umount,
# stat and setpriv come from the base image's util-linux and coreutils.
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get upgrade -y --with-new-pkgs \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends nfs-common cifs-utils \
    && for tool in /usr/sbin/mount.nfs /usr/sbin/mount.cifs /usr/bin/umount /usr/bin/stat /usr/bin/setpriv; do \
        test -x "$tool" || { echo "missing $tool" >&2; exit 1; }; done \
    && harness-record-container-packages apt \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/sdk
RUN mkdir -p /run/harness-storage /run/harness-storage-helper/credentials /srv/harness/workspaces
# Socket, token and credential directory use the helper's built-in defaults
# (/run/harness-storage/{helper.sock,token}, /run/harness-storage-helper/credentials).
# The helper listens only on its Unix socket. Kestrel already ignores the base image's
# HTTP port beside that explicit endpoint; clearing it removes the startup override warning.
ENV HARNESS_STORAGE_WORKSPACE_ROOT=/srv/harness/workspaces \
    DOTNET_EnableDiagnostics=0 \
    ASPNETCORE_HTTP_PORTS=
ENTRYPOINT ["dotnet", "/app/Harness.StorageHelper.dll"]
