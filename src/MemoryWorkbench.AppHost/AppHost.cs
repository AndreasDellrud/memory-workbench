using Microsoft.Extensions.Configuration;
using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using CommunityToolkit.Aspire.Hosting.Dapr;
using Projects;

var projectRoot = FindProjectRoot();
var daprCli = Path.Combine(projectRoot, ".tools", "dapr-cli", "dapr");
var daprRuntime = Path.Combine(projectRoot, ".local", "dapr-runtime");

var builder = DistributedApplication.CreateBuilder(args);

var postgresPassword = builder.AddParameterFromConfiguration(
    "postgres-password",
    "Parameters:postgres-password",
    secret: true);
var disposable = builder.Configuration.GetValue<bool>("Disposable:Enabled");
var metricsEnabled = builder.Configuration.GetValue("Metrics:Enabled", true);
var metricsEndpoint = builder.Configuration["Metrics:Endpoint"] ?? "http://127.0.0.1:4318/v1/metrics";
var resourcesPath = disposable ? RequiredDisposable("ResourcesPath") : null;
var placement = disposable ? RequiredDisposable("PlacementHostAddress") : null;
var scheduler = disposable ? RequiredDisposable("SchedulerHostAddress") : null;
if (disposable)
{
    if (!Directory.Exists(resourcesPath) || !Directory.EnumerateFiles(resourcesPath, "*.yaml").Any())
        throw new InvalidOperationException("Disposable mode requires private Dapr components.");
    Environment.SetEnvironmentVariable("NAMESPACE", RequiredDisposable("Namespace"));
}
var postgres = builder.AddPostgres("postgres", password: postgresPassword);
if (!disposable)
    postgres.WithDataVolume("memory-workbench-postgres-data");
var database = postgres.AddDatabase("workbench");

builder.AddDapr(options => options.DaprPath = daprCli);

var worker = builder.AddProject<MemoryWorkbench_Worker>("worker")
    .WithReference(database)
    .WithEnvironment("Metrics__Enabled", metricsEnabled ? "true" : "false")
    .WithEnvironment("Metrics__Endpoint", metricsEndpoint)
    .WithDaprSidecar(sidecar => sidecar
        .WithOptions(new DaprSidecarOptions
        {
            AppId = "memory-workbench-worker",
            RuntimePath = daprRuntime,
            ResourcesPaths = resourcesPath is null ? ImmutableHashSet<string>.Empty : ImmutableHashSet.Create(resourcesPath),
            PlacementHostAddress = placement,
            SchedulerHostAddress = scheduler
        }))
    .WithHttpHealthCheck("/health");

var api = builder.AddProject<MemoryWorkbench_Api>("api")
    .WithReference(database)
    .WithEnvironment("Metrics__Enabled", metricsEnabled ? "true" : "false")
    .WithEnvironment("Metrics__Endpoint", metricsEndpoint)
    .WithDaprSidecar(sidecar => sidecar
        .WithOptions(new DaprSidecarOptions
        {
            AppId = "memory-workbench-api",
            RuntimePath = daprRuntime,
            ResourcesPaths = resourcesPath is null ? ImmutableHashSet<string>.Empty : ImmutableHashSet.Create(resourcesPath),
            PlacementHostAddress = placement,
            SchedulerHostAddress = scheduler
        }))
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WaitFor(worker);

builder.Build().Run();

string RequiredDisposable(string key) =>
    !string.IsNullOrWhiteSpace(builder.Configuration[$"Disposable:{key}"])
        ? builder.Configuration[$"Disposable:{key}"]!
        : throw new InvalidOperationException($"Disposable:{key} is required; shared state fallback is forbidden.");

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
