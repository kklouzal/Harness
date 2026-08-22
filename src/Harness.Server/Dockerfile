FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Harness.Server/Harness.Server.csproj src/Harness.Server/
RUN dotnet restore src/Harness.Server/Harness.Server.csproj
COPY src/Harness.Server/ src/Harness.Server/
RUN dotnet publish src/Harness.Server/Harness.Server.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app .
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        bash \
        curl \
        fd-find \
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
RUN mkdir -p /var/lib/harness/workspaces && chown -R $APP_UID:0 /var/lib/harness
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Harness.Server.dll"]
