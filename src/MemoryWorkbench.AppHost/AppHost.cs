using Aspire.Hosting.ApplicationModel;
using CommunityToolkit.Aspire.Hosting.Dapr;
using Projects;

var projectRoot = FindProjectRoot();
var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
var daprCli = Path.Combine(projectRoot, ".tools", "dapr-cli", "dapr");
var daprRuntime = Path.Combine(projectRoot, ".local", "dapr-runtime");

var builder = DistributedApplication.CreateBuilder(args);

var postgresPassword = builder.AddParameterFromConfiguration(
    "postgres-password",
    "Parameters:postgres-password",
    secret: true);
var postgres = builder.AddPostgres("postgres", password: postgresPassword)
    .WithDataVolume("memory-workbench-postgres-data");
var database = postgres.AddDatabase("workbench");

builder.AddDapr(options => options.DaprPath = daprCli);

var worker = builder.AddProject<MemoryWorkbench_Worker>("worker")
    .WithReference(database)
    .WithDaprSidecar(sidecar => sidecar
        .WithOptions(new DaprSidecarOptions
        {
            AppId = "memory-workbench-worker",
            RuntimePath = daprRuntime
        }))
    .WithHttpHealthCheck("/health");

var api = builder.AddProject<MemoryWorkbench_Api>("api")
    .WithReference(database)
    .WithDaprSidecar(sidecar => sidecar
        .WithOptions(new DaprSidecarOptions
        {
            AppId = "memory-workbench-api",
            RuntimePath = daprRuntime
        }))
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WaitFor(worker);

builder.Build().Run();

static string FindProjectRoot()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        if (File.Exists(Path.Combine(directory.FullName, "global.json")))
        {
            return directory.FullName;
        }
    }

    throw new InvalidOperationException("Could not find the Memory Workbench repository root (global.json).");
}
