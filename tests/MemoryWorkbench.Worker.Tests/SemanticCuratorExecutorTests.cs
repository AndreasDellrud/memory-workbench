using System.Diagnostics.Metrics;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed class CliSemanticCuratorAdvisorTests
{
    [Fact]
    public void FromConfiguration_defaults_to_noop_when_disabled()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        var advisor = CliSemanticCuratorAdvisor.FromConfiguration(config);
        Assert.Same(NoOpSemanticCuratorAdvisor.Instance, advisor);
    }

    [Fact]
    public void FromConfiguration_creates_cli_advisor_when_enabled()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SemanticCurator:Enabled"] = "true",
                ["SemanticCurator:Provider"] = "agy",
                ["SemanticCurator:Executable"] = "/nonexistent/agy"
            })
            .Build();
        var advisor = CliSemanticCuratorAdvisor.FromConfiguration(config);
        Assert.IsType<CliSemanticCuratorAdvisor>(advisor);
    }

    [Fact]
    public async Task Advisor_fails_open_to_empty_when_executable_is_missing()
    {
        var advisor = new CliSemanticCuratorAdvisor(new SemanticCuratorOptions
        {
            Enabled = true,
            Provider = "agy",
            Executable = "/nonexistent/memory-workbench-missing-binary"
        });
        var now = DateTimeOffset.UtcNow;
        var active = new AgentMemoryRecord
        {
            Id = "a1",
            SubmissionId = "sub-a1",
            Project = "/synthetic/p",
            Kind = AgentMemoryKind.Observation,
            Text = "Fact A",
            SubmittedBy = "agent",
            Authority = MemoryAuthority.AgentObservation,
            Lifecycle = MemoryLifecycle.Active,
            Verification = MemoryVerification.Unverified,
            Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "s1", Locator = "1" },
            SubmittedAtUtc = now.AddMinutes(-5)
        };
        var pending = active with
        {
            Id = "p1",
            SubmissionId = "sub-p1",
            Text = "Fact B",
            Lifecycle = MemoryLifecycle.Pending,
            SubmittedAtUtc = now
        };

        var result = await advisor.AdviseAsync("/synthetic/p", [pending], [active], CancellationToken.None);
        Assert.Empty(result);
    }

    [Fact]
    public void ExtractAgyResponse_reads_response_from_final_success_json_line()
    {
        var stdout = """
            some diagnostic preamble
            {"status":"SUCCESS","conversation_id":"abc","response":"{\"assessments\":[]}"}
            """;

        var extracted = CliSemanticCuratorAdvisor.ExtractAgyResponse(stdout);
        Assert.Equal("{\"assessments\":[]}", extracted);
    }

    [Fact]
    public void ExtractAgyResponse_returns_null_on_error_status_or_invalid_json()
    {
        Assert.Null(CliSemanticCuratorAdvisor.ExtractAgyResponse("""{"status":"ERROR","response":"bad"}"""));
        Assert.Null(CliSemanticCuratorAdvisor.ExtractAgyResponse("not json"));
    }
}

public sealed partial class MemoryMaintenanceExecutorTests
{
    [WorkerPostgreSqlFact]
    public async Task Executor_applies_semantic_advisor_assessments_and_persists_disputed_and_duplicate_states()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_sem_{Guid.NewGuid():N}";
        var scope = "/synthetic/semantic-worker";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var existing = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "sem-1",
                Project = scope,
                Text = "Live Memory Workbench API listens on 127.0.0.1:5117.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-1", Locator = "turn/1" }
            }, now.AddMinutes(-5), CancellationToken.None)).Memory;

            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var baseExecutor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()));
            await baseExecutor.RunAsync("curator-sem-init", scope, MaintenanceRole.Curator, 10, existing.Id, CancellationToken.None);

            var contradicting = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "sem-2",
                Project = scope,
                Text = "Live Memory Workbench API listens on port 9090.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-2", Locator = "turn/2" }
            }, now, CancellationToken.None)).Memory;

            var fakeAdvisor = new StubSemanticCuratorAdvisor((_, pending, _) =>
            [
                new SemanticCuratorAssessment(
                    pending.Single().Id,
                    SemanticCuratorRelation.Contradicts,
                    existing.Id,
                    "Different API port claimed.",
                    "semantic-curator:stub")
            ]);

            var semanticExecutor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()),
                fakeAdvisor);

            var run = await semanticExecutor.RunAsync(
                "curator-sem-run",
                scope,
                MaintenanceRole.Curator,
                10,
                contradicting.Id,
                CancellationToken.None);

            Assert.Equal(2, run.ChangedItems);
            var updatedExisting = await repository.GetAsync(existing.Id, CancellationToken.None);
            var updatedNew = await repository.GetAsync(contradicting.Id, CancellationToken.None);
            Assert.Equal(MemoryLifecycle.Disputed, updatedExisting!.Lifecycle);
            Assert.Equal(MemoryLifecycle.Disputed, updatedNew!.Lifecycle);
            Assert.Equal(existing.Id, updatedNew.RelatedMemoryId);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [WorkerPostgreSqlFact]
    public async Task Executor_degrades_to_deterministic_curation_when_semantic_advisor_throws()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_sem_fail_{Guid.NewGuid():N}";
        var scope = "/synthetic/semantic-fallback";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var first = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "fallback-1",
                Project = scope,
                Text = "Existing observation.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-1", Locator = "turn/1" }
            }, now.AddMinutes(-2), CancellationToken.None)).Memory;

            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var baseExecutor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()));
            await baseExecutor.RunAsync("curator-fallback-1", scope, MaintenanceRole.Curator, 10, first.Id, CancellationToken.None);

            var second = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "fallback-2",
                Project = scope,
                Text = "Second observation while advisor is broken.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-2", Locator = "turn/2" }
            }, now, CancellationToken.None)).Memory;

            var brokenAdvisor = new StubSemanticCuratorAdvisor((_, _, _) =>
                throw new InvalidOperationException("Simulated provider outage"));

            var executor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()),
                brokenAdvisor);

            var run = await executor.RunAsync(
                "curator-fallback-2",
                scope,
                MaintenanceRole.Curator,
                10,
                second.Id,
                CancellationToken.None);

            Assert.Equal(1, run.ChangedItems);
            var persisted = await repository.GetAsync(second.Id, CancellationToken.None);
            Assert.Equal(MemoryLifecycle.Active, persisted!.Lifecycle);
            Assert.Equal(MemoryVerification.Unverified, persisted.Verification);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private sealed class StubSemanticCuratorAdvisor(
        Func<string, IReadOnlyList<AgentMemoryRecord>, IReadOnlyList<AgentMemoryRecord>, IReadOnlyList<SemanticCuratorAssessment>> handler)
        : ISemanticCuratorAdvisor
    {
        public Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync(
            string scopeKey,
            IReadOnlyList<AgentMemoryRecord> pendingRecords,
            IReadOnlyList<AgentMemoryRecord> activeRecords,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(scopeKey, pendingRecords, activeRecords));
    }
}
