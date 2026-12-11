using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public sealed class WorkbenchRepository(IDocumentStore store)
{
    public async Task<(SourceArchive Archive, IngestionRecord Ingestion, bool Created)> ArchiveAsync(
        SourceArchive archive,
        CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archive.Id, cancellationToken);
        var deletion = await session.LoadAsync<SourceDeletionRecord>(archive.Id, cancellationToken);
        if (deletion is not null)
        {
            throw new SourcePreviouslyDeletedException(archive.Id);
        }

        var existingArchive = await session.LoadAsync<SourceArchive>(archive.Id, cancellationToken);
        var existingIngestion = await session.LoadAsync<IngestionRecord>(archive.Id, cancellationToken);

        if (existingArchive is not null && !string.Equals(existingArchive.Sha256, archive.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The archive identifier does not match its stored source hash.");
        }

        if (existingArchive is null)
        {
            session.Store(archive);
        }

        var ingestion = existingIngestion ?? new IngestionRecord
        {
            Id = archive.Id,
            ArchiveId = archive.Id,
            WorkflowInstanceId = $"ingest-v2-{archive.Id}",
            Status = IngestionStatus.Archived,
            CreatedAtUtc = archive.ArchivedAtUtc,
            UpdatedAtUtc = archive.ArchivedAtUtc
        };
        if (existingIngestion is null)
        {
            session.Store(ingestion);
        }

        if (NeedsIngestion(ingestion))
            await DurableJobQueue.EnqueueAsync(session, DurableJob.ForIngestion(archive.Id), cancellationToken);

        await session.SaveChangesAsync(cancellationToken);
        return (existingArchive ?? archive, ingestion, existingArchive is null);
    }

    internal static bool NeedsIngestion(IngestionRecord ingestion) =>
        ingestion.Status is IngestionStatus.Archived or IngestionStatus.Processing
        || ingestion.Status == IngestionStatus.AwaitingReview && ingestion.CandidateCount == 0;

    public async Task ProcessIngestionAsync(
        string archiveId,
        SourceParserDispatcher parser,
        FixtureCandidateExtractor extractor,
        CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken);
        if (ingestion is null || !NeedsIngestion(ingestion))
            return;

        if (ingestion.Status == IngestionStatus.AwaitingReview)
        {
            session.Store(ingestion with { Status = IngestionStatus.Reviewed, UpdatedAtUtc = DateTimeOffset.UtcNow });
        }
        else
        {
            var archive = await session.LoadAsync<SourceArchive>(archiveId, cancellationToken)
                ?? throw new SourceCatalogueIncompleteException(archiveId);
            try
            {
                var source = parser.Parse(archive.FileName, archive.OriginalBytes);
                var candidates = extractor.Extract(source, archiveId);
                await StageCandidatesAsync(session, ingestion, source, candidates, cancellationToken);
            }
            catch (SourceFormatException exception)
            {
                session.Store(ingestion with
                {
                    Status = IngestionStatus.Failed,
                    Failure = exception.Message,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
            }
        }

        await session.SaveChangesAsync(cancellationToken);
    }

    public async Task<SourceArchive?> GetArchiveAsync(string archiveId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<SourceArchive>(archiveId, cancellationToken);
    }

    public async Task<IngestionRecord?> GetIngestionAsync(string archiveId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken);
    }

    public async Task<IReadOnlyList<SourceArchive>> GetArchivesAsync(CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<SourceArchive>()
            .OrderByDescending(archive => archive.ArchivedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<IngestionRecord>> GetIngestionsAsync(CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<IngestionRecord>()
            .OrderByDescending(ingestion => ingestion.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<SourceDeletionRecord?> GetSourceDeletionAsync(
        string archiveId,
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<SourceDeletionRecord>(archiveId, cancellationToken);
    }

    public async Task<SourceExportPackage?> ExportSourceAsync(
        string archiveId,
        CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        var archive = await session.LoadAsync<SourceArchive>(archiveId, cancellationToken);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken);
        if (archive is null && ingestion is null)
        {
            return null;
        }

        if (archive is null || ingestion is null)
        {
            throw new SourceCatalogueIncompleteException(archiveId);
        }

        if (ingestion.Status is not IngestionStatus.Reviewed and not IngestionStatus.Failed)
        {
            throw new SourceExportNotTerminalException(archiveId, ingestion.Status);
        }

        var candidates = await session.Query<KnowledgeCandidate>()
            .Where(candidate => candidate.ArchiveId == archiveId)
            .OrderBy(candidate => candidate.SourceSequence)
            .ThenBy(candidate => candidate.Id)
            .ToListAsync(cancellationToken);
        var reviewHistory = await session.Query<ReviewHistory>()
            .Where(entry => entry.ArchiveId == archiveId)
            .OrderBy(entry => entry.ReviewedAtUtc)
            .ThenBy(entry => entry.Id)
            .ToListAsync(cancellationToken);

        return SourceExportPackage.Create(archive, ingestion, candidates, reviewHistory);
    }

    public async Task<SourceLifecycleLease> AcquireSourceLifecycleLeaseAsync(
        string archiveId,
        CancellationToken cancellationToken)
    {
        var session = store.LightweightSession();
        try
        {
            await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
            var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken);
            return new SourceLifecycleLease(session, ingestion);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public async Task<SourceDeletionResult> DeleteSourceAsync(
        string archiveId,
        string confirmedSha256,
        string confirmedTerminalWorkflowInstanceId,
        DateTimeOffset deletedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        var existingDeletion = await session.LoadAsync<SourceDeletionRecord>(archiveId, cancellationToken);
        if (existingDeletion is not null)
        {
            return string.Equals(existingDeletion.Sha256, confirmedSha256, StringComparison.OrdinalIgnoreCase)
                ? new SourceDeletionResult(SourceDeletionOutcome.AlreadyDeleted, existingDeletion)
                : new SourceDeletionResult(SourceDeletionOutcome.HashMismatch, existingDeletion);
        }

        var archive = await session.LoadAsync<SourceArchive>(archiveId, cancellationToken);
        if (archive is null)
        {
            return new SourceDeletionResult(SourceDeletionOutcome.NotFound);
        }

        if (!string.Equals(archive.Sha256, confirmedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new SourceDeletionResult(SourceDeletionOutcome.HashMismatch);
        }

        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken);
        if (ingestion is null)
        {
            return new SourceDeletionResult(SourceDeletionOutcome.InvalidState);
        }

        if (!string.Equals(
                ingestion.WorkflowInstanceId,
                confirmedTerminalWorkflowInstanceId,
                StringComparison.Ordinal))
        {
            return new SourceDeletionResult(SourceDeletionOutcome.WorkflowNotTerminal, CurrentStatus: ingestion.Status);
        }

        if (ingestion.Status is not IngestionStatus.Reviewed and not IngestionStatus.Failed)
        {
            return new SourceDeletionResult(SourceDeletionOutcome.NotTerminal, CurrentStatus: ingestion.Status);
        }

        var candidates = await session.Query<KnowledgeCandidate>()
            .Where(candidate => candidate.ArchiveId == archiveId)
            .ToListAsync(cancellationToken);
        var reviewHistory = await session.Query<ReviewHistory>()
            .Where(entry => entry.ArchiveId == archiveId)
            .ToListAsync(cancellationToken);
        var tombstone = new SourceDeletionRecord
        {
            Id = archive.Id,
            Sha256 = archive.Sha256,
            WorkflowInstanceId = ingestion.WorkflowInstanceId,
            PriorStatus = ingestion.Status,
            CandidateCount = candidates.Count,
            ReviewHistoryCount = reviewHistory.Count,
            DeletedAtUtc = deletedAtUtc
        };

        session.Insert(tombstone);
        session.Delete(archive);
        session.Delete(ingestion);
        foreach (var candidate in candidates)
        {
            session.Delete(candidate);
        }

        foreach (var history in reviewHistory)
        {
            session.Delete(history);
        }

        await AcceptedWorkRepository.LockCaptureAsync(session, cancellationToken);
        var acceptedReviews = await session.Query<AcceptedReviewRequest>()
            .Where(request => request.ArchiveId == archiveId).ToListAsync(cancellationToken);
        foreach (var request in acceptedReviews)
            session.Store(request with { State = AcceptedWorkState.Obsolete, Reviewer = null, Decision = null });

        await session.SaveChangesAsync(cancellationToken);
        return new SourceDeletionResult(SourceDeletionOutcome.Deleted, tombstone);
    }

    internal static async Task AcquireSourceLifecycleLockAsync(
        IDocumentSession session,
        string archiveId,
        CancellationToken cancellationToken)
    {
        await session.BeginTransactionAsync(cancellationToken);
        await using var command = session.Connection.CreateCommand();
        command.CommandText = "select pg_advisory_xact_lock(hashtextextended(@archive_id, 0))";
        command.Parameters.AddWithValue("archive_id", NpgsqlTypes.NpgsqlDbType.Text, archiveId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeCandidate>> GetCandidatesAsync(
        string archiveId,
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<KnowledgeCandidate>()
            .Where(candidate => candidate.ArchiveId == archiveId)
            .OrderBy(candidate => candidate.SourceSequence)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeCandidate>> GetCandidatesForProjectAsync(
        string project,
        CancellationToken cancellationToken,
        int? limit = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit ?? 1, 1);
        await using var session = store.QuerySession();
        return await GetCandidatesForProjectAsync(session, project, cancellationToken, limit);
    }

    internal static async Task<IReadOnlyList<KnowledgeCandidate>> GetCandidatesForProjectAsync(
        IQuerySession session, string project, CancellationToken cancellationToken, int? limit)
    {
        var query = session.Query<KnowledgeCandidate>()
            .Where(candidate => candidate.Project == project)
            .OrderBy(candidate => candidate.ArchiveId)
            .ThenBy(candidate => candidate.SourceSequence);
        return await (limit is { } maximum ? query.Take(maximum) : query).ToListAsync(cancellationToken);
    }

    public async Task<KnowledgeCandidate?> GetCandidateAsync(string candidateId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<KnowledgeCandidate>(candidateId, cancellationToken);
    }

    public async Task SetProcessingAsync(string archiveId, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        await ThrowIfDeletedAsync(session, archiveId, cancellationToken);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken)
            ?? throw new InvalidOperationException($"No import record exists for archive '{archiveId}'.");

        session.Store(ingestion with
        {
            Status = IngestionStatus.Processing,
            Failure = null,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await session.SaveChangesAsync(cancellationToken);
    }

    public async Task StoreCandidatesAsync(
        string archiveId,
        SourceSession source,
        IReadOnlyList<KnowledgeCandidate> candidates,
        CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        await ThrowIfDeletedAsync(session, archiveId, cancellationToken);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken)
            ?? throw new InvalidOperationException($"No import record exists for archive '{archiveId}'.");

        await StageCandidatesAsync(session, ingestion, source, candidates, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
    }

    private static async Task StageCandidatesAsync(
        IDocumentSession session,
        IngestionRecord ingestion,
        SourceSession source,
        IReadOnlyList<KnowledgeCandidate> candidates,
        CancellationToken cancellationToken)
    {
        foreach (var candidate in candidates)
        {
            var existing = await session.LoadAsync<KnowledgeCandidate>(candidate.Id, cancellationToken);
            if (existing is null)
            {
                session.Store(candidate);
            }
        }

        session.Store(ingestion with
        {
            Status = candidates.Count == 0 ? IngestionStatus.Reviewed : IngestionStatus.AwaitingReview,
            CandidateCount = candidates.Count,
            SourceId = source.SourceId,
            Project = source.Project,
            SourceFormat = source.Format,
            Synthetic = source.Synthetic,
            Failure = null,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public async Task SetFailedAsync(string archiveId, string failure, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        await ThrowIfDeletedAsync(session, archiveId, cancellationToken);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken)
            ?? throw new InvalidOperationException($"No import record exists for archive '{archiveId}'.");

        session.Store(ingestion with
        {
            Status = IngestionStatus.Failed,
            Failure = failure,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await session.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> GetPendingCandidateCountAsync(string archiveId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<KnowledgeCandidate>()
            .Where(candidate => candidate.ArchiveId == archiveId && candidate.ReviewDecision == ReviewDecision.Pending)
            .CountAsync(cancellationToken);
    }

    public async Task SetReviewedAsync(string archiveId, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        await ThrowIfDeletedAsync(session, archiveId, cancellationToken);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken)
            ?? throw new InvalidOperationException($"No import record exists for archive '{archiveId}'.");

        session.Store(ingestion with
        {
            Status = IngestionStatus.Reviewed,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await session.SaveChangesAsync(cancellationToken);
    }

    public async Task<KnowledgeCandidate> ReviewCandidateAsync(
        string expectedArchiveId,
        string candidateId,
        ReviewDecision decision,
        string reviewer,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        reviewer = reviewer.Trim();
        await using var session = store.LightweightSession();
        await AcquireSourceLifecycleLockAsync(session, expectedArchiveId, cancellationToken);
        await ThrowIfDeletedAsync(session, expectedArchiveId, cancellationToken);
        await AcceptedWorkRepository.LockCaptureAsync(session, cancellationToken);
        var accepted = await session.LoadAsync<AcceptedReviewRequest>(
            AcceptedReviewRequest.RequestId(expectedArchiveId, candidateId), cancellationToken);
        if (accepted is not null && (accepted.Decision != decision || accepted.Reviewer != reviewer.Trim()))
            throw new AcceptedWorkConflictException(accepted.Id);
        var candidate = await session.LoadAsync<KnowledgeCandidate>(candidateId, cancellationToken)
            ?? throw new CandidateNotFoundException(candidateId);

        if (candidate.ArchiveId != expectedArchiveId)
        {
            throw new CandidateNotFoundException(candidateId);
        }

        if (candidate.ReviewDecision != ReviewDecision.Pending)
        {
            if (candidate.ReviewDecision == decision)
            {
                if (accepted is not null && accepted.State == AcceptedWorkState.Pending)
                {
                    var history = await session.LoadAsync<ReviewHistory>(candidateId + ":review", cancellationToken);
                    if (history is not null && history.Decision == accepted.Decision && history.Reviewer == accepted.Reviewer
                        && candidate.ReviewedBy == accepted.Reviewer)
                    {
                        session.Store(accepted with { State = AcceptedWorkState.Applied });
                        await session.SaveChangesAsync(cancellationToken);
                    }
                }
                return candidate;
            }

            throw new ReviewConflictException(candidateId, candidate.ReviewDecision);
        }

        var reviewedAt = DateTimeOffset.UtcNow;
        var reviewedCandidate = candidate with
        {
            ReviewDecision = decision,
            ReviewedAtUtc = reviewedAt,
            ReviewedBy = reviewer
        };
        session.Store(reviewedCandidate);
        if (accepted is not null) session.Store(accepted with { State = AcceptedWorkState.Applied });
        session.Store(new ReviewHistory
        {
            Id = $"{candidate.Id}:review",
            CandidateId = candidate.Id,
            ArchiveId = candidate.ArchiveId,
            Decision = decision,
            Reviewer = reviewer,
            ReviewedAtUtc = reviewedAt
        });

        var ingestion = await session.LoadAsync<IngestionRecord>(candidate.ArchiveId, cancellationToken)
            ?? throw new InvalidOperationException($"No import record exists for archive '{candidate.ArchiveId}'.");
        var pendingCount = await session.Query<KnowledgeCandidate>()
            .Where(item => item.ArchiveId == candidate.ArchiveId && item.ReviewDecision == ReviewDecision.Pending)
            .CountAsync(cancellationToken);
        var remaining = pendingCount - 1;
        session.Store(ingestion with
        {
            Status = remaining <= 0 ? IngestionStatus.Reviewed : IngestionStatus.AwaitingReview,
            UpdatedAtUtc = reviewedAt
        });

        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (ConcurrencyException)
        {
            await using var latestSession = store.QuerySession();
            var latest = await latestSession.LoadAsync<KnowledgeCandidate>(candidateId, cancellationToken);
            if (latest?.ArchiveId == expectedArchiveId && latest.ReviewDecision == decision)
            {
                return latest;
            }

            throw new ReviewConflictException(candidateId, latest?.ReviewDecision ?? candidate.ReviewDecision);
        }

        return reviewedCandidate;
    }

    private static async Task ThrowIfDeletedAsync(IDocumentSession session, string archiveId, CancellationToken cancellationToken)
    {
        if (await session.LoadAsync<SourceDeletionRecord>(archiveId, cancellationToken) is not null)
            throw new SourcePreviouslyDeletedException(archiveId);
    }
}

public sealed class CandidateNotFoundException(string candidateId)
    : Exception($"Candidate '{candidateId}' does not exist.");

public sealed class ReviewConflictException(string candidateId, ReviewDecision currentDecision)
    : Exception($"Candidate '{candidateId}' already has review decision '{currentDecision}'.");

public sealed class SourceLifecycleLease : IAsyncDisposable
{
    private readonly IDocumentSession session;

    internal SourceLifecycleLease(IDocumentSession session, IngestionRecord? ingestion)
    {
        this.session = session;
        Ingestion = ingestion;
    }

    public IngestionRecord? Ingestion { get; }

    public ValueTask DisposeAsync() => session.DisposeAsync();
}
