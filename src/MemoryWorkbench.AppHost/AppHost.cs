using Microsoft.Extensions.Configuration;
using Projects;

var builder = DistributedApplication.CreateBuilder(args);

var postgresPassword = builder.AddParameterFromConfiguration(
    "postgres-password",
    "Parameters:postgres-password",
    secret: true);
var disposable = builder.Configuration.GetValue<bool>("Disposable:Enabled");
var metricsEnabled = builder.Configuration.GetValue("Metrics:Enabled", true);
var metricsEndpoint = builder.Configuration["Metrics:Endpoint"] ?? "http://127.0.0.1:4318/v1/metrics";
var postgres = builder.AddPostgres("postgres", password: postgresPassword);
if (!disposable)
    postgres.WithDataVolume("memory-workbench-postgres-data");
var database = postgres.AddDatabase("workbench");

builder.AddProject<MemoryWorkbench_Api>("api")
    .WithReference(database)
    .WithEnvironment("Metrics__Enabled", metricsEnabled ? "true" : "false")
    .WithEnvironment("Metrics__Endpoint", metricsEndpoint)
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WaitFor(database);

builder.Build().Run();
