using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using Microsoft.Extensions.DependencyInjection;

namespace MemoryWorkbench.Persistence;

public sealed class WorkbenchRepository(IDocumentStore store)
{
    public async Task<(SourceArchive Archive, IngestionRecord Ingestion, bool Created)> ArchiveAsync(
        SourceArchive archive,
        CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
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

        await session.SaveChangesAsync(cancellationToken);
        return (existingArchive ?? archive, ingestion, existingArchive is null);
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
        CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.Query<KnowledgeCandidate>()
            .Where(candidate => candidate.Project == project)
            .OrderBy(candidate => candidate.ArchiveId)
            .ThenBy(candidate => candidate.SourceSequence)
            .ToListAsync(cancellationToken);
    }

    public async Task<KnowledgeCandidate?> GetCandidateAsync(string candidateId, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<KnowledgeCandidate>(candidateId, cancellationToken);
    }

    public async Task SetProcessingAsync(string archiveId, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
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
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken)
            ?? throw new InvalidOperationException($"No import record exists for archive '{archiveId}'.");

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
            Status = IngestionStatus.AwaitingReview,
            CandidateCount = candidates.Count,
            SourceId = source.SourceId,
            Project = source.Project,
            SourceFormat = source.Format,
            Synthetic = source.Synthetic,
            Failure = null,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await session.SaveChangesAsync(cancellationToken);
    }

    public async Task SetFailedAsync(string archiveId, string failure, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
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
        await using var session = store.LightweightSession();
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
}

public sealed class CandidateNotFoundException(string candidateId)
    : Exception($"Candidate '{candidateId}' does not exist.");

public sealed class ReviewConflictException(string candidateId, ReviewDecision currentDecision)
    : Exception($"Candidate '{candidateId}' already has review decision '{currentDecision}'.");
