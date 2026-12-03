using MemoryWorkbench.Api.Jobs;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed partial class MemoryMaintenanceExecutorTests
{
    [WorkerPostgreSqlFact]
    public async Task Metrics_observe_returned_reused_failed_and_cancelled_executor_attempts()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = "mwb_metrics_" + Guid.NewGuid().ToString("N");
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = services.GetRequiredService<IMeterFactory>();
        var measurements = new ConcurrentQueue<(string Name, string? Unit, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory)) observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((i, v, t, _) => measurements.Enqueue((i.Name, i.Unit, v, t.ToArray().ToDictionary(p => p.Key, p => p.Value))));
        listener.SetMeasurementEventCallback<double>((i, v, t, _) => measurements.Enqueue((i.Name, i.Unit, v, t.ToArray().ToDictionary(p => p.Key, p => p.Value))));
        listener.Start();
        var metrics = new WorkbenchMetrics(factory);
        try
        {
            using var store = OpenStore(connectionString, schema);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var executor = new MemoryMaintenanceExecutor(new AgentMemoryRepository(store), new MemoryMaintenancePlanner(), new CountingEvidenceReader(), metrics);
            var run = await executor.RunAsync("sentinel-run", "sentinel-project", MaintenanceRole.Curator, 10, null, default);
            var reused = await executor.RunAsync(run.Id, run.Project, MaintenanceRole.Curator, 10, "sentinel-report", default);
            Assert.Equal(run.CompletedAtUtc, reused.CompletedAtUtc);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.RunAsync("cancelled", "sentinel-project", MaintenanceRole.Curator, 10, null, cancelled.Token));
            using var unavailable = OpenStore("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1", "unused");
            var failing = new MemoryMaintenanceExecutor(new AgentMemoryRepository(unavailable), new MemoryMaintenancePlanner(), new CountingEvidenceReader(), metrics);
            await Assert.ThrowsAnyAsync<Exception>(() => failing.RunAsync("sentinel-failure", "sentinel-project", MaintenanceRole.Verifier, 10, null, default));
            Assert.Equal(new[] { "returned", "reused", "cancelled", "failed" }, measurements.Where(m => m.Name == "mwb.maintenance.attempts").Select(m => m.Tags["outcome"]));
            Assert.Equal(4, measurements.Count(m => m.Name == "mwb.maintenance.duration" && m.Unit == "s" && m.Value >= 0));
            Assert.All(measurements, m =>
            {
                Assert.Equal(new[] { "outcome", "role" }, m.Tags.Keys.Order());
                Assert.DoesNotContain("sentinel", string.Join(",", m.Tags.Values));
            });
        }
        finally { await DropSchemaAsync(connectionString, schema); }
    }
}
