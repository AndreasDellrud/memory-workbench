using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed partial class OwnerScopePersistenceTests
{
    [PostgreSqlFact]
    public async Task Owner_and_personal_scopes_support_storage_idempotency_curation_expiry_and_strict_isolation()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_owner_scope_{Guid.NewGuid():N}";
        var ownerScope = "owner:andreas";
        var personalScope = "personal";
        var projectScope = "/synthetic/project-alpha";
        var now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var acceptedWork = new AcceptedWorkRepository(store);
            var planner = new MemoryMaintenancePlanner();
            var composer = new ProjectContextComposer(new FixedTimeProvider(now.AddMinutes(5)));

            var ownerSubmission = Observation("shared-id", ownerScope, "Workstation runs PostgreSQL on loopback.", MemoryScopeKind.Owner);
            var personalSubmission = Observation("shared-id", personalScope, "Personal note about backup cadence.", MemoryScopeKind.Owner);
            var projectSubmission = Observation("shared-id", projectScope, "Project alpha uses .NET 11.", MemoryScopeKind.Project);
            var ownerBanter = Observation("banter-1", ownerScope, "Always deploy on Fridays without checking.", MemoryScopeKind.Owner) with
            {
                Kind = AgentMemoryKind.Conversation
            };
            var ownerExpiring = Observation("expiring-1", ownerScope, "Temporary maintenance window active.", MemoryScopeKind.Owner) with
            {
                ValidUntilUtc = now.AddMinutes(2)
            };

            var storedOwner = await repository.SubmitAsync(ownerSubmission, now, CancellationToken.None);
            var retryOwner = await repository.SubmitAsync(ownerSubmission, now.AddSeconds(5), CancellationToken.None);
            var storedPersonal = await repository.SubmitAsync(personalSubmission, now, CancellationToken.None);
            var storedProject = await repository.SubmitAsync(projectSubmission, now, CancellationToken.None);
            await repository.SubmitAsync(ownerBanter, now.AddSeconds(1), CancellationToken.None);
            await repository.SubmitAsync(ownerExpiring, now.AddSeconds(2), CancellationToken.None);

            Assert.True(storedOwner.Created);
            Assert.False(retryOwner.Created);
            Assert.Equal(storedOwner.Memory.Id, retryOwner.Memory.Id);
            Assert.Equal(MemoryScopeKind.Owner, storedOwner.Memory.ScopeKind);
            Assert.Equal(MemoryAuthority.AgentObservation, storedOwner.Memory.Authority);
            Assert.Equal(MemoryVerification.Unverified, storedOwner.Memory.Verification);
            Assert.Equal(3, new[] { storedOwner.Memory.Id, storedPersonal.Memory.Id, storedProject.Memory.Id }.Distinct(StringComparer.Ordinal).Count());

            await Assert.ThrowsAsync<MemorySubmissionConflictException>(() =>
                repository.SubmitAsync(ownerSubmission with { Text = "Mutated payload." }, now.AddSeconds(10), CancellationToken.None));

            // Accepted work ledger stays isolated by exact scope.
            var ownerBatch = await acceptedWork.ReadBatchAsync(ownerScope, 100, 0, null, CancellationToken.None);
            var projectBatch = await acceptedWork.ReadBatchAsync(projectScope, 100, 0, null, CancellationToken.None);
            Assert.Equal(3, ownerBatch.Maintenance.Count);
            Assert.Single(projectBatch.Maintenance);

            // Curate owner scope only — project and personal scopes remain untouched.
            var curatorRun = await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curator-owner-1", ownerScope, MaintenanceRole.Curator, 10, now.AddMinutes(1)),
                planner,
                CancellationToken.None);
            Assert.Equal(MemoryScopeKind.Owner, curatorRun.ScopeKind);
            Assert.Equal(1, curatorRun.ExcludedItems);
            Assert.Equal(MemoryLifecycle.Pending, (await repository.GetAsync(storedProject.Memory.Id, CancellationToken.None))!.Lifecycle);
            Assert.Equal(MemoryLifecycle.Pending, (await repository.GetAsync(storedPersonal.Memory.Id, CancellationToken.None))!.Lifecycle);

            // Retrieve owner context after ownerExpiring has elapsed (at now + 5m, even before expiry sweep).
            var ownerMemories = await repository.GetForProjectAsync(ownerScope, CancellationToken.None);
            var ownerContext = composer.Compose(ownerScope, [], ownerMemories);
            Assert.False(ownerContext.Abstained);
            Assert.Equal(MemoryScopeKind.Owner, ownerContext.ScopeKind);
            Assert.Equal(storedOwner.Memory.Id, Assert.Single(ownerContext.Memories).Id);
            Assert.Equal(MemoryAuthority.AgentObservation, ownerContext.Memories[0].Authority);
            Assert.Equal(MemoryVerification.Unverified, ownerContext.Memories[0].Verification);
            Assert.Single(ownerContext.StaleMemories);

            // Project and personal scopes still abstain because they have not been curated, and owner scope does not bleed into them.
            var projectContext = composer.Compose(projectScope, [], await repository.GetForProjectAsync(projectScope, CancellationToken.None));
            Assert.True(projectContext.Abstained);
            Assert.Equal(MemoryScopeKind.Project, projectContext.ScopeKind);

            var personalContext = composer.Compose(personalScope, [], await repository.GetForProjectAsync(personalScope, CancellationToken.None));
            Assert.True(personalContext.Abstained);
            Assert.Equal(MemoryScopeKind.Owner, personalContext.ScopeKind);

            // Cross-scope owner correction is rejected.
            await Assert.ThrowsAsync<MemoryScopeConflictException>(() =>
                repository.ApplyOwnerCorrectionAsync(
                    new OwnerMemoryCorrection(
                        "bad-cross-scope",
                        storedProject.Memory.Id,
                        ownerScope,
                        "Cross-scope correction must fail.",
                        "andreas",
                        "Scope isolation test.",
                        ownerSubmission.Evidence),
                    now.AddMinutes(6),
                    CancellationToken.None));

            // Same-scope owner correction succeeds and supersedes the original observation in owner scope.
            var correction = await repository.ApplyOwnerCorrectionAsync(
                new OwnerMemoryCorrection(
                    "owner-corr-1",
                    storedOwner.Memory.Id,
                    ownerScope,
                    "Workstation runs PostgreSQL 18.3 on loopback port 5518.",
                    "andreas",
                    "Owner clarification.",
                    ownerSubmission.Evidence),
                now.AddMinutes(6),
                CancellationToken.None);
            Assert.Equal(MemoryAuthority.OwnerCorrection, correction.Authority);
            Assert.Equal(MemoryScopeKind.Owner, correction.ScopeKind);

            var afterCorrection = composer.Compose(ownerScope, [], await repository.GetForProjectAsync(ownerScope, CancellationToken.None));
            Assert.Equal(correction.Id, Assert.Single(afterCorrection.Memories).Id);
            Assert.Equal(storedOwner.Memory.Id, Assert.Single(afterCorrection.SupersededMemories).Id);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private static AgentMemorySubmission Observation(
        string id,
        string scope,
        string text,
        MemoryScopeKind? scopeKind = null) => new()
        {
            SubmissionId = id,
            Project = scope,
            ScopeKind = scopeKind,
            Text = text,
            SubmittedBy = "synthetic-agent",
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence
            {
                SourceType = "synthetic-session",
                SourceId = $"session-{id}",
                Locator = $"turn/{id}"
            },
            Uncertainty = "Reported observation only."
        };

    private static IDocumentStore OpenStore(string connectionString, string schemaName) =>
        DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.DatabaseSchemaName = schemaName;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryMaintenanceRun>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryVerificationAssessment>();
            options.Schema.For<AcceptedReviewRequest>();
            options.Schema.For<AcceptedMaintenanceRequest>();
            options.Schema.For<AcceptedWorkGeneration>();
        });

    private static async Task DropSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
