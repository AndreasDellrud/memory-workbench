using MemoryWorkbench.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics.Metrics;
using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Api.Jobs;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed partial class MemoryMaintenanceExecutorTests
{
    [WorkerPostgreSqlFact]
    public async Task Completed_run_replay_returns_before_reading_evidence()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_replay_{Guid.NewGuid():N}";
        var run = new MemoryMaintenanceRun
        {
            Id = "verifier-completed-run",
            Project = "/synthetic/completed-replay",
            Role = MaintenanceRole.Verifier,
            MaxItems = 10,
            EligibleItems = 0,
            ExaminedItems = 0,
            ChangedItems = 0,
            DuplicateItems = 0,
            ExcludedItems = 0,
            StaleItems = 0,
            SupportedItems = 0,
            RefutedItems = 0,
            ContestedItems = 0,
            UnsupportedItems = 0,
            UnavailableEvidenceItems = 0,
            BudgetExhausted = false,
            StartedAtUtc = DateTimeOffset.UtcNow,
            CompletedAtUtc = DateTimeOffset.UtcNow
        };

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            await using (var session = store.LightweightSession())
            {
                session.Store(run);
                await session.SaveChangesAsync();
            }

            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var reader = new CountingEvidenceReader();
            var executor = new MemoryMaintenanceExecutor(
                new AgentMemoryRepository(store),
                new MemoryMaintenancePlanner(),
                reader,
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()));

            var replay = await executor.RunAsync(
                run.Id,
                run.Project,
                MaintenanceRole.Verifier,
                10,
                "unused-report",
                CancellationToken.None);

            Assert.Equal(run.CompletedAtUtc, replay.CompletedAtUtc);
            Assert.Equal(0, reader.CallCount);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private static IDocumentStore OpenStore(string connectionString, string schemaName) =>
        DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.DatabaseSchemaName = schemaName;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryMaintenanceRun>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryVerificationAssessment>();
        });

    private static async Task DropSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }

    private sealed class CountingEvidenceReader : IVerificationEvidenceReader
    {
        public int CallCount { get; private set; }

        public ValueTask<TrustedVerificationExamination> ExamineAsync(
            AgentMemoryRecord report,
            AgentMemoryRecord? target,
            DateTimeOffset examinedAtUtc,
            CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("Completed run replay must not read evidence.");
        }
    }
}

public sealed class WorkerPostgreSqlFactAttribute : FactAttribute
{
    public WorkerPostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")))
        {
            Skip = "Set MEMORY_WORKBENCH_TEST_DATABASE to run PostgreSQL worker integration tests.";
        }
    }
}
