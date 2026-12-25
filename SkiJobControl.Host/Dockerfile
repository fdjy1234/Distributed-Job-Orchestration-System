# syntax=docker/dockerfile:1
# Host image bundles the Worker so the Host can spawn it as a child process.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY SkiJobControl.slnx Directory.Build.props ./
COPY SkiJobControl.Core/SkiJobControl.Core.csproj SkiJobControl.Core/
COPY SkiJobControl.Protos/SkiJobControl.Protos.csproj SkiJobControl.Protos/
COPY SkiJobControl.Host/SkiJobControl.Host.csproj SkiJobControl.Host/
COPY SkiJobControl.Worker/SkiJobControl.Worker.csproj SkiJobControl.Worker/
RUN dotnet restore SkiJobControl.Host/SkiJobControl.Host.csproj && dotnet restore SkiJobControl.Worker/SkiJobControl.Worker.csproj
COPY SkiJobControl.Core/ SkiJobControl.Core/
COPY SkiJobControl.Protos/ SkiJobControl.Protos/
COPY SkiJobControl.Host/ SkiJobControl.Host/
COPY SkiJobControl.Worker/ SkiJobControl.Worker/
ARG VERSION=0.0.0-dev
RUN dotnet publish SkiJobControl.Host/SkiJobControl.Host.csproj -c Release -o /app/host --no-restore -p:Version="$VERSION" \
 && dotnet publish SkiJobControl.Worker/SkiJobControl.Worker.csproj -c Release -o /app/worker --no-restore -p:Version="$VERSION"

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
LABEL org.opencontainers.image.source=https://github.com/fdjy1234/Distributed-Job-Orchestration-System
WORKDIR /app
COPY --from=build /app/host ./
COPY --from=build /app/worker ./worker/
# Launch the worker through the shared runtime (no apphost dependency)
ENV Host__WorkerPath=dotnet \
    Host__WorkerArguments=/app/worker/SkiJobControl.Worker.dll \
    Host__ConsoleUrl=http://console:5250 \
    Repository__Provider=File \
    Repository__JobsFilePath=/data/jobs.json
# Pre-create /data owned by the non-root user so named volumes inherit writable ownership.
RUN mkdir -p /data && chown "$APP_UID" /data
VOLUME ["/data"]
USER $APP_UID
ENTRYPOINT ["dotnet", "SkiJobControl.Host.dll"]
