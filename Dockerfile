# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json ./
COPY Directory.Build.props ./
COPY Directory.Build.targets ./
COPY Directory.Packages.props ./
COPY ProjectBeacon.sln ./
COPY ProjectBeacon.Domain/ProjectBeacon.Domain.csproj ProjectBeacon.Domain/
COPY ProjectBeacon.Infrastructure/ProjectBeacon.Infrastructure.csproj ProjectBeacon.Infrastructure/
COPY ProjectBeacon.Application/ProjectBeacon.Application.csproj ProjectBeacon.Application/
COPY ProjectBeacon.API/ProjectBeacon.API.csproj ProjectBeacon.API/
COPY ProjectBeacon.Web/ProjectBeacon.Web.csproj ProjectBeacon.Web/
COPY ProjectBeacon.Worker/ProjectBeacon.Worker.csproj ProjectBeacon.Worker/
COPY ProjectBeacon.OpsAgent/ProjectBeacon.OpsAgent.csproj ProjectBeacon.OpsAgent/
COPY ProjectBeacon.DockerLogProxy/ProjectBeacon.DockerLogProxy.csproj ProjectBeacon.DockerLogProxy/
COPY . .
# Restore only after COPY . . has brought in the full source tree. The SDK adds the
# implicit Microsoft.AspNetCore.App.Internal.Assets package reference (carrier of the
# Blazor _framework static web assets: blazor.web.js, blazor.server.js, etc.) only while
# the project sources are present. Restoring against the bare .csproj files before COPY
# silently omits it, so the published image has no wwwroot/_framework: blazor.web.js 404s
# at runtime and the deploy static-web-assets gate (deploy/compose/upgrade.sh step 5c) fails.
RUN dotnet restore ProjectBeacon.Web/ProjectBeacon.Web.csproj
RUN dotnet restore ProjectBeacon.Worker/ProjectBeacon.Worker.csproj
RUN dotnet restore ProjectBeacon.OpsAgent/ProjectBeacon.OpsAgent.csproj
RUN dotnet restore ProjectBeacon.DockerLogProxy/ProjectBeacon.DockerLogProxy.csproj
ARG BEACON_GIT_SHA=unknown
ARG BEACON_VERSION=0.1.0
RUN dotnet publish ProjectBeacon.Web/ProjectBeacon.Web.csproj -c Release -o /app --no-restore \
    -p:Version=${BEACON_VERSION} \
 && dotnet publish ProjectBeacon.Worker/ProjectBeacon.Worker.csproj -c Release -o /app/worker --no-restore \
    -p:Version=${BEACON_VERSION} \
 && dotnet publish ProjectBeacon.OpsAgent/ProjectBeacon.OpsAgent.csproj -c Release -o /app/ops-agent --no-restore \
    -p:Version=${BEACON_VERSION} \
 && dotnet publish ProjectBeacon.DockerLogProxy/ProjectBeacon.DockerLogProxy.csproj -c Release -o /app/docker-log-proxy --no-restore \
    -p:Version=${BEACON_VERSION}

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
# The Ubuntu 26.04 base ships /usr/bin/pebble, a Go binary that is not owned by any
# apt package and is never invoked by this image (the entrypoint is `dotnet`). Its
# embedded Go 1.27.x / golang.org/x/net v0.62.0 runtime carries HIGH CVEs that the
# release security-scan gate blocks on, and apt-get cannot patch it. Removing it
# keeps this unused, vulnerable binary out of the final image filesystem.
RUN rm -f /usr/bin/pebble
# Keep the entire runtime layer current with the configured repositories.
# The default .NET 11 images are Ubuntu Resolute based (the 11.0 tag resolves to
# the same digest as 11.0-resolute), so apt-get applies; an allowlist is
# insufficient because newly disclosed HIGH/CRITICAL CVEs can affect packages
# that were not previously known to need an upgrade.
RUN apt-get update \
    && apt-get upgrade -y --no-install-recommends \
    && apt-get clean \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ARG BEACON_GIT_SHA=unknown
ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production
ENV BEACON_MIGRATE_ON_START=false
ENV BEACON_GIT_SHA=${BEACON_GIT_SHA}
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "ProjectBeacon.Web.dll"]
