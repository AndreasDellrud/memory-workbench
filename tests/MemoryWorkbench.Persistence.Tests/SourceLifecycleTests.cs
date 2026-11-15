using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed class SourceLifecycleTests
{
    [PostgreSqlFact]
    public async Task ExportThenDeletePreservesPackageAndPreventsWorkflowResurrection()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_source_lifecycle_{Guid.NewGuid():N}";
        var originalBytes = Encoding.UTF8.GetBytes("authorized synthetic source bytes");
        var archiveId = Convert.ToHexStringLower(SHA256.HashData(originalBytes));
        var unrelatedBytes = Encoding.UTF8.GetBytes("unrelated authorized synthetic source");
        var unrelatedId = Convert.ToHexStringLower(SHA256.HashData(unrelatedBytes));
        var now = DateTimeOffset.UtcNow;
        var candidate = Candidate(archiveId, "candidate-primary", ReviewDecision.Accepted, now);

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await using (var session = store.LightweightSession())
            {
                session.Store(Archive(archiveId, originalBytes, now));
                session.Store(Ingestion(archiveId, IngestionStatus.Reviewed, now, candidateCount: 1));
                session.Store(candidate);
                session.Store(new ReviewHistory
                {
                    Id = $"{candidate.Id}:review",
                    CandidateId = candidate.Id,
                    ArchiveId = archiveId,
                    Decision = ReviewDecision.Accepted,
                    Reviewer = "synthetic-reviewer",
                    ReviewedAtUtc = now
                });
                session.Store(Archive(unrelatedId, unrelatedBytes, now));
                session.Store(Ingestion(unrelatedId, IngestionStatus.Failed, now, candidateCount: 0));
                await session.SaveChangesAsync();
            }

            var repository = new WorkbenchRepository(store);
            var export = await repository.ExportSourceAsync(archiveId, CancellationToken.None);
            Assert.NotNull(export);

            using (var zip = new ZipArchive(new MemoryStream(export.Bytes), ZipArchiveMode.Read))
            {
                var originalEntry = Assert.Single(zip.Entries, entry => entry.FullName == "original.bin");
                await using (var exportedOriginal = new MemoryStream())
                {
                    await using var originalStream = originalEntry.Open();
                    await originalStream.CopyToAsync(exportedOriginal);
                    Assert.Equal(originalBytes, exportedOriginal.ToArray());
                }

                var manifestEntry = Assert.Single(zip.Entries, entry => entry.FullName == "manifest.json");
                await using var manifestStream = manifestEntry.Open();
                var manifest = await JsonSerializer.DeserializeAsync<SourceExportManifest>(
                    manifestStream,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        Converters = { new JsonStringEnumConverter() }
                    });
                Assert.NotNull(manifest);
                Assert.Equal(SourceExportPackage.Format, manifest.Format);
                Assert.Equal(archiveId, manifest.Archive.Id);
                Assert.Equal(archiveId, manifest.Archive.Sha256);
                Assert.Equal(originalBytes.LongLength, manifest.Archive.OriginalLength);
                Assert.Equal(IngestionStatus.Reviewed, manifest.Ingestion.Status);
                Assert.Equal(candidate.Id, Assert.Single(manifest.Candidates).Id);
                var review = Assert.Single(manifest.ReviewHistory);
                Assert.Equal(candidate.Id, review.CandidateId);
                Assert.Equal("synthetic-reviewer", review.Reviewer);
            }

            var mismatch = await repository.DeleteSourceAsync(
                archiveId,
                new string('0', 64),
                WorkflowId(archiveId),
                now.AddMinutes(1),
                CancellationToken.None);
            Assert.Equal(SourceDeletionOutcome.HashMismatch, mismatch.Outcome);
            Assert.NotNull(await repository.GetArchiveAsync(archiveId, CancellationToken.None));

            var deletedAt = now.AddMinutes(2);
            var deleted = await repository.DeleteSourceAsync(
                archiveId,
                archiveId,
                WorkflowId(archiveId),
                deletedAt,
                CancellationToken.None);
            Assert.Equal(SourceDeletionOutcome.Deleted, deleted.Outcome);
            Assert.Equal(1, deleted.Tombstone?.CandidateCount);
            Assert.Equal(1, deleted.Tombstone?.ReviewHistoryCount);
            Assert.Equal(WorkflowId(archiveId), deleted.Tombstone?.WorkflowInstanceId);
            Assert.Equal(IngestionStatus.Reviewed, deleted.Tombstone?.PriorStatus);
            Assert.Equal(deletedAt, deleted.Tombstone?.DeletedAtUtc);
            Assert.DoesNotContain(
                "authorized synthetic source bytes",
                JsonSerializer.Serialize(deleted.Tombstone),
                StringComparison.Ordinal);

            Assert.Null(await repository.GetArchiveAsync(archiveId, CancellationToken.None));
            Assert.Null(await repository.GetIngestionAsync(archiveId, CancellationToken.None));
            Assert.Null(await repository.GetCandidateAsync(candidate.Id, CancellationToken.None));
            Assert.Null(await repository.ExportSourceAsync(archiveId, CancellationToken.None));
            Assert.NotNull(await repository.GetArchiveAsync(unrelatedId, CancellationToken.None));
            Assert.NotNull(await repository.GetIngestionAsync(unrelatedId, CancellationToken.None));

            await using (var query = store.QuerySession())
            {
                var deletedHistory = await query.Query<ReviewHistory>()
                    .Where(entry => entry.ArchiveId == archiveId)
                    .ToListAsync();
                Assert.Empty(deletedHistory);
            }

            var replay = await repository.DeleteSourceAsync(
                archiveId,
                archiveId,
                WorkflowId(archiveId),
                now.AddMinutes(3),
                CancellationToken.None);
            Assert.Equal(SourceDeletionOutcome.AlreadyDeleted, replay.Outcome);
            Assert.Equal(deletedAt, replay.Tombstone?.DeletedAtUtc);

            await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => repository.ArchiveAsync(
                Archive(archiveId, originalBytes, now.AddMinutes(4)),
                CancellationToken.None));
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task DeleteRefusesSourceWhoseIngestionIsNotTerminal()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_source_active_{Guid.NewGuid():N}";
        var originalBytes = Encoding.UTF8.GetBytes("active authorized synthetic source");
        var archiveId = Convert.ToHexStringLower(SHA256.HashData(originalBytes));
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await using (var session = store.LightweightSession())
            {
                session.Store(Archive(archiveId, originalBytes, now));
                session.Store(Ingestion(archiveId, IngestionStatus.AwaitingReview, now, candidateCount: 1));
                session.Store(Candidate(archiveId, "candidate-active", ReviewDecision.Pending, null));
                await session.SaveChangesAsync();
            }

            var repository = new WorkbenchRepository(store);
            var result = await repository.DeleteSourceAsync(
                archiveId,
                archiveId,
                WorkflowId(archiveId),
                now.AddMinutes(1),
                CancellationToken.None);

            Assert.Equal(SourceDeletionOutcome.NotTerminal, result.Outcome);
            Assert.Equal(IngestionStatus.AwaitingReview, result.CurrentStatus);
            Assert.NotNull(await repository.GetArchiveAsync(archiveId, CancellationToken.None));
            Assert.Null(await repository.GetSourceDeletionAsync(archiveId, CancellationToken.None));
            await Assert.ThrowsAsync<SourceExportNotTerminalException>(() =>
                repository.ExportSourceAsync(archiveId, CancellationToken.None));
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task ConcurrentDeleteIsIdempotentAfterTerminalWorkflowWasConfirmed()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_source_concurrent_delete_{Guid.NewGuid():N}";
        var originalBytes = Encoding.UTF8.GetBytes("concurrent authorized synthetic source");
        var archiveId = Convert.ToHexStringLower(SHA256.HashData(originalBytes));
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await using (var session = store.LightweightSession())
            {
                session.Store(Archive(archiveId, originalBytes, now));
                session.Store(Ingestion(archiveId, IngestionStatus.Reviewed, now, candidateCount: 0));
                await session.SaveChangesAsync();
            }

            var repository = new WorkbenchRepository(store);
            var staleWorkflow = await repository.DeleteSourceAsync(
                archiveId,
                archiveId,
                "ingest-v2-a-different-source",
                now.AddMinutes(1),
                CancellationToken.None);
            Assert.Equal(SourceDeletionOutcome.WorkflowNotTerminal, staleWorkflow.Outcome);
            Assert.NotNull(await repository.GetArchiveAsync(archiveId, CancellationToken.None));

            var first = repository.DeleteSourceAsync(
                archiveId,
                archiveId,
                WorkflowId(archiveId),
                now.AddMinutes(2),
                CancellationToken.None);
            var second = repository.DeleteSourceAsync(
                archiveId,
                archiveId,
                WorkflowId(archiveId),
                now.AddMinutes(3),
                CancellationToken.None);
            var outcomes = (await Task.WhenAll(first, second))
                .Select(result => result.Outcome)
                .Order()
                .ToArray();

            Assert.Equal(
                [SourceDeletionOutcome.Deleted, SourceDeletionOutcome.AlreadyDeleted],
                outcomes);
            Assert.Null(await repository.GetArchiveAsync(archiveId, CancellationToken.None));
            Assert.NotNull(await repository.GetSourceDeletionAsync(archiveId, CancellationToken.None));
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task ExportRejectsIncompleteCatalogueInsteadOfReportingNotFound()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_source_incomplete_export_{Guid.NewGuid():N}";
        var originalBytes = Encoding.UTF8.GetBytes("incomplete authorized synthetic source");
        var archiveId = Convert.ToHexStringLower(SHA256.HashData(originalBytes));

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await using (var session = store.LightweightSession())
            {
                session.Store(Archive(archiveId, originalBytes, DateTimeOffset.UtcNow));
                await session.SaveChangesAsync();
            }

            var repository = new WorkbenchRepository(store);
            await Assert.ThrowsAsync<SourceCatalogueIncompleteException>(() =>
                repository.ExportSourceAsync(archiveId, CancellationToken.None));
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task ExportWaitingBehindDeleteCannotReadAPreDeletionSnapshot()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_source_export_delete_{Guid.NewGuid():N}";
        var originalBytes = Encoding.UTF8.GetBytes("serialized authorized synthetic source");
        var archiveId = Convert.ToHexStringLower(SHA256.HashData(originalBytes));
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await using (var session = store.LightweightSession())
            {
                session.Store(Archive(archiveId, originalBytes, now));
                session.Store(Ingestion(archiveId, IngestionStatus.Reviewed, now, candidateCount: 0));
                await session.SaveChangesAsync();
            }

            var repository = new WorkbenchRepository(store);
            Task<SourceDeletionResult> deletionTask;
            Task<SourceExportPackage?> exportTask;
            await using (var sourceLease = await repository.AcquireSourceLifecycleLeaseAsync(
                             archiveId,
                             CancellationToken.None))
            {
                Assert.NotNull(sourceLease.Ingestion);
                deletionTask = repository.DeleteSourceAsync(
                    archiveId,
                    archiveId,
                    WorkflowId(archiveId),
                    now.AddMinutes(1),
                    CancellationToken.None);
                await Task.Delay(100);
                Assert.False(deletionTask.IsCompleted);

                exportTask = repository.ExportSourceAsync(archiveId, CancellationToken.None);
                await Task.Delay(100);
                Assert.False(exportTask.IsCompleted);
            }

            Assert.Equal(SourceDeletionOutcome.Deleted, (await deletionTask).Outcome);
            Assert.Null(await exportTask);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private static SourceArchive Archive(string archiveId, byte[] originalBytes, DateTimeOffset archivedAtUtc) => new()
    {
        Id = archiveId,
        Sha256 = archiveId,
        FileName = "synthetic.jsonl",
        ContentType = "application/x-ndjson",
        OriginalBytes = originalBytes,
        ArchivedAtUtc = archivedAtUtc
    };

    private static IngestionRecord Ingestion(
        string archiveId,
        IngestionStatus status,
        DateTimeOffset atUtc,
        int candidateCount) => new()
        {
            Id = archiveId,
            ArchiveId = archiveId,
            WorkflowInstanceId = WorkflowId(archiveId),
            Status = status,
            SourceId = "synthetic-source",
            Project = "memory-workbench-tests",
            SourceFormat = "memory-workbench-synthetic-session-v1",
            Synthetic = true,
            CandidateCount = candidateCount,
            CreatedAtUtc = atUtc,
            UpdatedAtUtc = atUtc
        };

    private static string WorkflowId(string archiveId) => $"ingest-v2-{archiveId}";

    private static KnowledgeCandidate Candidate(
        string archiveId,
        string candidateId,
        ReviewDecision decision,
        DateTimeOffset? reviewedAtUtc) => new()
        {
            Id = candidateId,
            ArchiveId = archiveId,
            SourceId = "synthetic-source",
            Project = "memory-workbench-tests",
            SourceFormat = "memory-workbench-synthetic-session-v1",
            SourceRecordId = "record-1",
            SourceSequence = 1,
            Actor = "synthetic-agent",
            Category = CandidateCategory.Assertion,
            Text = "Synthetic source lifecycle assertion.",
            EvidenceLink = "synthetic://source/record-1",
            EvidenceRecordIds = ["record-1"],
            SupersedesCandidateIds = [],
            SupersededByCandidateIds = [],
            Validity = ClaimValidity.CurrentInSource,
            EvidenceLevel = EvidenceLevel.SourceAssertion,
            ReviewDecision = decision,
            ReviewedAtUtc = reviewedAtUtc,
            ReviewedBy = reviewedAtUtc is null ? null : "synthetic-reviewer"
        };

    private static IDocumentStore OpenStore(string connectionString, string schemaName) =>
        DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.DatabaseSchemaName = schemaName;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<KnowledgeCandidate>().UseOptimisticConcurrency(true);
        });

    private static async Task DropSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }
}
