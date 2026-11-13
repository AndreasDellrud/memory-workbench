using Marten;
using JasperFx;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Npgsql;
using System.Text.Json;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed class ReviewDecisionRecoveryTests
{
    [PostgreSqlFact]
    public async Task DurableReviewEventSurvivesProcessRestartAndReplayRemainsIdempotent()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_review_test_{Guid.NewGuid():N}";
        var archiveId = Guid.NewGuid().ToString("N");
        var candidateId = Guid.NewGuid().ToString("N");
        var originalBytes = System.Text.Encoding.UTF8.GetBytes("synthetic original source bytes");
        var durableEventPayload = JsonSerializer.SerializeToUtf8Bytes(new ReviewDecisionEvent(
            archiveId,
            candidateId,
            ReviewDecision.Accepted,
            "synthetic-reviewer"));

        try
        {
            using (var initialStore = OpenStore(connectionString, schemaName))
            {
                await using var session = initialStore.LightweightSession();
                var now = DateTimeOffset.UtcNow;
                session.Store(new SourceArchive
                {
                    Id = archiveId,
                    Sha256 = "synthetic-test-hash",
                    FileName = "synthetic.json",
                    ContentType = "application/json",
                    OriginalBytes = originalBytes,
                    ArchivedAtUtc = now
                });
                session.Store(new IngestionRecord
                {
                    Id = archiveId,
                    ArchiveId = archiveId,
                    WorkflowInstanceId = $"ingest-v2-{archiveId}",
                    Status = IngestionStatus.AwaitingReview,
                    CandidateCount = 1,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                session.Store(new KnowledgeCandidate
                {
                    Id = candidateId,
                    ArchiveId = archiveId,
                    SourceId = "synthetic-test-source",
                    Project = "memory-workbench-tests",
                    SourceFormat = "synthetic-fixture-v1",
                    SourceRecordId = "synthetic-record",
                    SourceSequence = 1,
                    Actor = "synthetic-actor",
                    Category = CandidateCategory.Assertion,
                    Text = "Synthetic persistence test candidate.",
                    EvidenceLink = "synthetic://test/record",
                    EvidenceRecordIds = ["synthetic-record"],
                    SupersedesCandidateIds = [],
                    SupersededByCandidateIds = [],
                    Validity = ClaimValidity.CurrentInSource,
                    EvidenceLevel = EvidenceLevel.SourceAssertion,
                    ReviewDecision = ReviewDecision.Pending
                });
                await session.SaveChangesAsync();
            }

            DateTimeOffset? firstReviewAt;
            using (var restartedStore = OpenStore(connectionString, schemaName))
            {
                var repository = new WorkbenchRepository(restartedStore);
                var pendingAfterRestart = await repository.GetCandidateAsync(candidateId, CancellationToken.None);
                await using (var pendingQuery = restartedStore.QuerySession())
                {
                    var historyBeforeDelivery = await pendingQuery.Query<ReviewHistory>()
                        .Where(entry => entry.CandidateId == candidateId)
                        .ToListAsync();
                    Assert.Empty(historyBeforeDelivery);
                }

                Assert.Equal(ReviewDecision.Pending, pendingAfterRestart?.ReviewDecision);

                var deliveredEvent = JsonSerializer.Deserialize<ReviewDecisionEvent>(durableEventPayload)
                    ?? throw new InvalidOperationException("The durable review event did not deserialize.");
                var first = await repository.ReviewCandidateAsync(
                    deliveredEvent.ArchiveId,
                    deliveredEvent.CandidateId,
                    deliveredEvent.Decision,
                    deliveredEvent.Reviewer,
                    CancellationToken.None);
                var replay = await repository.ReviewCandidateAsync(
                    deliveredEvent.ArchiveId,
                    deliveredEvent.CandidateId,
                    deliveredEvent.Decision,
                    deliveredEvent.Reviewer,
                    CancellationToken.None);
                firstReviewAt = first.ReviewedAtUtc;

                Assert.Equal(first.ReviewedAtUtc, replay.ReviewedAtUtc);
                Assert.Equal(ReviewDecision.Accepted, replay.ReviewDecision);
                await Assert.ThrowsAsync<ReviewConflictException>(() => repository.ReviewCandidateAsync(
                    archiveId, candidateId, ReviewDecision.Rejected, "synthetic-reviewer", CancellationToken.None));
            }

            using (var verifiedStore = OpenStore(connectionString, schemaName))
            {
                await using var query = verifiedStore.QuerySession();
                var archive = await query.LoadAsync<SourceArchive>(archiveId);
                var candidate = await query.LoadAsync<KnowledgeCandidate>(candidateId);
                var history = await query.Query<ReviewHistory>()
                    .Where(entry => entry.CandidateId == candidateId)
                    .ToListAsync();
                var ingestion = await query.LoadAsync<IngestionRecord>(archiveId);

                Assert.Equal(originalBytes, archive?.OriginalBytes);
                Assert.Equal($"ingest-v2-{archiveId}", ingestion?.WorkflowInstanceId);
                Assert.Equal(IngestionStatus.Reviewed, ingestion?.Status);
                Assert.Equal(ReviewDecision.Accepted, candidate?.ReviewDecision);
                Assert.Equal(firstReviewAt, candidate?.ReviewedAtUtc);
                Assert.Single(history);
                Assert.Equal(ReviewDecision.Accepted, history[0].Decision);
                Assert.Equal("synthetic-reviewer", history[0].Reviewer);
            }
        }
        finally
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }

    private static IDocumentStore OpenStore(string connectionString, string schemaName) =>
        DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.DatabaseSchemaName = schemaName;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<KnowledgeCandidate>().UseOptimisticConcurrency(true);
        });
}

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")))
        {
            Skip = "Set MEMORY_WORKBENCH_TEST_DATABASE to run PostgreSQL persistence integration tests.";
        }
    }
}
