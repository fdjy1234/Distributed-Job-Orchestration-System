# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY SkiJobControl.slnx Directory.Build.props ./
COPY SkiJobControl.Core/SkiJobControl.Core.csproj SkiJobControl.Core/
COPY SkiJobControl.Protos/SkiJobControl.Protos.csproj SkiJobControl.Protos/
COPY SkiJobControl.Console/SkiJobControl.Console.csproj SkiJobControl.Console/
RUN dotnet restore SkiJobControl.Console/SkiJobControl.Console.csproj
COPY SkiJobControl.Core/ SkiJobControl.Core/
COPY SkiJobControl.Protos/ SkiJobControl.Protos/
COPY SkiJobControl.Console/ SkiJobControl.Console/
ARG VERSION=0.0.0-dev
RUN dotnet publish SkiJobControl.Console/SkiJobControl.Console.csproj -c Release -o /app --no-restore -p:Version="$VERSION"

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
LABEL org.opencontainers.image.source=https://github.com/fdjy1234/Distributed-Job-Orchestration-System
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
# Pre-create /data owned by the non-root user so named volumes inherit writable ownership.
RUN mkdir -p /data && chown "$APP_UID" /data
ENV Repository__Provider=File \
    Repository__JobsFilePath=/data/jobs.json
VOLUME ["/data"]
# HTTP/1.1 (UI, REST, SignalR) and HTTP/2 (gRPC)
EXPOSE 5249 5250
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s \
  CMD curl -fsS http://localhost:5249/health || exit 1
USER $APP_UID
ENTRYPOINT ["dotnet", "SkiJobControl.Console.dll"]
