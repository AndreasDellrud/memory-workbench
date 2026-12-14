# Validate tag backfill on Windows

Run from the checkout root in PowerShell with the SDK from `global.json` and Docker running Linux containers. The test starts an in-process Workbench worker with an explicit path to the synthetic .NET executable `CuratorFixture.exe`. No provider installation, login, live configuration or existing database is needed.

```powershell
$name = "mwb-jsonl-" + [guid]::NewGuid().ToString("N")
$password = [guid]::NewGuid().ToString("N")
$previous = $env:MEMORY_WORKBENCH_TEST_DATABASE
docker run --detach --rm --name $name --publish 127.0.0.1::5432 --env "POSTGRES_PASSWORD=$password" postgres:17.9
if ($LASTEXITCODE) { throw "Could not start disposable PostgreSQL" }
try {
    $port = (docker port $name 5432/tcp).Split(':')[-1]
    if ($port -notmatch '^\d+$') { throw "Missing mapped port" }
    for ($i = 0; $i -lt 60; $i++) {
        docker exec $name pg_isready -h 127.0.0.1 -U postgres
        if (!$LASTEXITCODE) { break }
        Start-Sleep -Seconds 1
    }
    if ($LASTEXITCODE) { throw "PostgreSQL unavailable" }
    $env:MEMORY_WORKBENCH_TEST_DATABASE = "Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$password"
    dotnet test tests/MemoryWorkbench.Api.Tests --filter "FullyQualifiedName~Copilot_jsonl_backfill"
    if ($LASTEXITCODE) { throw "Backfill test failed" }
} finally {
    $env:MEMORY_WORKBENCH_TEST_DATABASE = $previous
    docker rm --force --volumes $name
}
```

Expect one passed test and zero skipped. It checks JSONL mode with no model override, CRLF output, persisted tags on three of three records, and safe run diagnostics for failed, invalid, empty and rejected responses. This exercise excludes real CLI discovery, authentication and service-account permissions.

In the exact scope panel, compare the last completed run ID with the queued ID. The item budget limits eligible records examined. The separate curator deadline limits elapsed time. Batch counts describe the final outcome per batch after any provider fallback. Received proposals count array entries before filtering. Usable proposals pass batch validation but can still be skipped if records change before persistence. Historical runs may lack diagnostics.

## Portable Windows x64 smoke

Use a fresh PowerShell 7 process on a disposable test machine. For the source
test above, install the x64 SDK system-wide so the isolated fixture can find
.NET 11 without inheriting DOTNET_ROOT. For a portable package, build on any
.NET 11 SDK host from the checkout root into two empty directories.

```powershell
dotnet publish src/MemoryWorkbench.Api -c Release -r win-x64 --self-contained true -o portable/api
if ($LASTEXITCODE) { throw "API publish failed" }
dotnet publish src/MemoryWorkbench.Caller -c Release -r win-x64 --self-contained true -o portable/caller
if ($LASTEXITCODE) { throw "Caller publish failed" }
```

Copy both complete directories including wwwroot. The API hosts the durable
worker. Neither executable needs a separate .NET installation. Git-based routing
requires Git for Windows in an absolute PATH directory. The explicit override
below needs no Git. The machine needs Docker with Linux containers.

From the directory containing api and caller, use this loopback-only check.
It starts the API with a clean environment and both provider roles disabled.
Use only fresh published files with the default appsettings. This checks the
worker health and exact standalone MCP read without submitting anything.

```powershell
$ErrorActionPreference = 'Stop'
$name = "mwb-portable-" + [guid]::NewGuid().ToString("N")
$password = [guid]::NewGuid().ToString("N")
$previous = $env:AGENTOS_MEMORY_SCOPE
$api = $null
docker run --detach --rm --name $name --publish 127.0.0.1::5432 --env "POSTGRES_PASSWORD=$password" postgres:18.3
if ($LASTEXITCODE) { throw "PostgreSQL start failed" }
try {
    $port = (docker port $name 5432/tcp).Split(':')[-1]
    if ($port -notmatch '^\d+$') { throw "Missing mapped port" }
    for ($i = 0; $i -lt 60; $i++) {
        docker exec $name pg_isready -h 127.0.0.1 -U postgres
        if (!$LASTEXITCODE) { break }
        Start-Sleep 1
    }
    if ($LASTEXITCODE) { throw "PostgreSQL unavailable" }
    $start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path .\api\MemoryWorkbench.Api.exe).Path)
    $start.WorkingDirectory = (Resolve-Path .\api).Path
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.Environment.Clear()
    foreach ($key in 'SystemRoot','TEMP','TMP','USERPROFILE','LOCALAPPDATA','APPDATA') {
        $start.Environment[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    $start.Environment['ConnectionStrings__workbench'] = "Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$password"
    $start.Environment['ASPNETCORE_URLS'] = 'http://127.0.0.1:0'
    $start.Environment['SemanticCurator__Enabled'] = 'false'
    $start.Environment['Verifier__Enabled'] = 'false'
    $api = [Diagnostics.Process]::Start($start)
    do {
        $line = $api.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(60)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "API exited before listening" }
    } until ($line -match 'Now listening on: http://127\.0\.0\.1:(\d+)')
    $apiPort = $Matches[1]
    $drain = $api.StandardOutput.ReadToEndAsync()
    $health = Invoke-RestMethod "http://127.0.0.1:$apiPort/health" -MaximumRetryCount 10 -RetryIntervalSec 1
    if ($health.backgroundWorker -ne 'Healthy') { throw "Worker unavailable" }
    $env:AGENTOS_MEMORY_SCOPE = 'Fixture/Ångström'
    $raw = & .\caller\MemoryWorkbench.Caller.exe standalone-read $apiPort
    if ($LASTEXITCODE) { throw "Caller failed" }
    $context = $raw | ConvertFrom-Json
    if ($context.project -cne $env:AGENTOS_MEMORY_SCOPE -or !$context.abstained) { throw "Unexpected context" }
} finally {
    $env:AGENTOS_MEMORY_SCOPE = $previous
    if ($api -and !$api.HasExited) { $api.Kill($true); $api.WaitForExit() }
    docker rm --force --volumes $name
}
```

For a separately authorized deployment, resolve native provider executables
under the worker identity. Use absolute .exe paths in the role settings when
the service PATH differs from the interactive PATH. A .cmd or .ps1 shim alone
is insufficient. Discovery and execution both use disposable homes and the
worker's allowlisted token environment. Interactive sign-in and model
availability require separate verification in that environment.
