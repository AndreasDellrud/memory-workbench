FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/MemoryWorkbench.Api/MemoryWorkbench.Api.csproj src/MemoryWorkbench.Api/
COPY src/MemoryWorkbench.Core/MemoryWorkbench.Core.csproj src/MemoryWorkbench.Core/
COPY src/MemoryWorkbench.Persistence/MemoryWorkbench.Persistence.csproj src/MemoryWorkbench.Persistence/
COPY src/MemoryWorkbench.Telemetry/MemoryWorkbench.Telemetry.csproj src/MemoryWorkbench.Telemetry/
RUN dotnet restore src/MemoryWorkbench.Api/MemoryWorkbench.Api.csproj
COPY src/MemoryWorkbench.Api/ src/MemoryWorkbench.Api/
COPY src/MemoryWorkbench.Core/ src/MemoryWorkbench.Core/
COPY src/MemoryWorkbench.Persistence/ src/MemoryWorkbench.Persistence/
COPY src/MemoryWorkbench.Telemetry/ src/MemoryWorkbench.Telemetry/
COPY fixtures/verification/authorized-synthetic-evidence.json fixtures/verification/
RUN dotnet publish src/MemoryWorkbench.Api/MemoryWorkbench.Api.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/ ./
ENV ASPNETCORE_URLS=http://0.0.0.0:5117 \
    AllowedHosts="localhost;*.localhost;127.0.0.1;[::1]"
EXPOSE 5117
USER $APP_UID
HEALTHCHECK --interval=5s --timeout=3s --start-period=20s --retries=5 \
    CMD ["curl", "--fail", "--silent", "--show-error", "http://127.0.0.1:5117/health"]
ENTRYPOINT ["dotnet", "MemoryWorkbench.Api.dll"]
