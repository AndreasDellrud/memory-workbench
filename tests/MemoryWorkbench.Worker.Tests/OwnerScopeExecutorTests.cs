using System.Diagnostics.Metrics;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Telemetry;
using MemoryWorkbench.Api.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed partial class MemoryMaintenanceExecutorTests
{
    [WorkerPostgreSqlFact]
    public async Task Executor_curates_and_verifies_owner_scope_without_touching_project_scope()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_owner_{Guid.NewGuid():N}";
        var ownerScope = "owner:andreas";
        var projectScope = "/synthetic/worker-project";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var ownerObs = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "owner-worker-1",
                Project = ownerScope,
                ScopeKind = MemoryScopeKind.Owner,
                Text = "Workstation hosts PostgreSQL on loopback.",
                SubmittedBy = "synthetic-agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-1", Locator = "turn/1" }
            }, now, CancellationToken.None)).Memory;
            var projectObs = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "project-worker-1",
                Project = projectScope,
                ScopeKind = MemoryScopeKind.Project,
                Text = "Project memory remains untouched by owner-scope maintenance.",
                SubmittedBy = "synthetic-agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-2", Locator = "turn/2" }
            }, now, CancellationToken.None)).Memory;

            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var executor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()));

            var curatorRun = await executor.RunAsync(
                "curator-owner-worker",
                ownerScope,
                MaintenanceRole.Curator,
                10,
                ownerObs.Id,
                CancellationToken.None);
            var verifierRun = await executor.RunAsync(
                "verifier-owner-worker",
                ownerScope,
                MaintenanceRole.Verifier,
                10,
                ownerObs.Id,
                CancellationToken.None);

            Assert.Equal(MemoryScopeKind.Owner, curatorRun.ScopeKind);
            Assert.Equal(MemoryScopeKind.Owner, verifierRun.ScopeKind);
            Assert.Equal(1, curatorRun.ExaminedItems);
            Assert.Equal(1, verifierRun.UnsupportedItems);

            var updatedOwner = await repository.GetAsync(ownerObs.Id, CancellationToken.None);
            var untouchedProject = await repository.GetAsync(projectObs.Id, CancellationToken.None);
            Assert.Equal(MemoryLifecycle.Active, updatedOwner!.Lifecycle);
            Assert.Equal(MemoryVerification.Unverified, updatedOwner.Verification);
            Assert.Equal(MemoryAuthority.AgentObservation, updatedOwner.Authority);
            Assert.Equal(MemoryLifecycle.Pending, untouchedProject!.Lifecycle);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }
}
