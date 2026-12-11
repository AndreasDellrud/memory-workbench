using Marten;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Persistence;

public sealed class AcceptedWorkRepository(IDocumentStore store)
{
    // The short database-only critical section serializes capture and phase bookkeeping.
    // Review paths take the source lock before the accepted-work lock.
    internal static async Task BeginCaptureAsync(IDocumentSession session, CancellationToken cancellationToken)
    {
        await session.BeginTransactionAsync(cancellationToken);
        await LockCaptureAsync(session, cancellationToken);
    }

    internal static async Task LockCaptureAsync(IDocumentSession session, CancellationToken cancellationToken)
    {
        await using var command = session.Connection.CreateCommand();
        command.CommandText = "select pg_advisory_xact_lock(hashtextextended('memory-workbench:accepted-work', 0))";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> NextGenerationAsync(IDocumentSession session, CancellationToken cancellationToken)
    {
        var generation = await session.LoadAsync<AcceptedWorkGeneration>("capture", cancellationToken)
            ?? new AcceptedWorkGeneration();
        session.Store(generation with { Value = checked(generation.Value + 1) });
        return generation.Value + 1;
    }

    public async Task<AcceptedReviewRequest?> GetReviewAsync(string id, CancellationToken cancellationToken)
    {
        await using var session = store.QuerySession();
        return await session.LoadAsync<AcceptedReviewRequest>(id, cancellationToken);
    }

    public async Task<AcceptedReviewRequest> AcceptReviewAsync(
        string archiveId, string candidateId, ReviewDecision decision, string reviewer, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (reviewer.Length > 128 || decision is not ReviewDecision.Accepted and not ReviewDecision.Rejected)
            throw new ArgumentException("A bounded reviewer and final review decision are required.");
        await using var session = store.LightweightSession();
        await WorkbenchRepository.AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        await LockCaptureAsync(session, cancellationToken);
        if (await session.LoadAsync<SourceDeletionRecord>(archiveId, cancellationToken) is not null)
            throw new SourcePreviouslyDeletedException(archiveId);
        var candidate = await session.LoadAsync<KnowledgeCandidate>(candidateId, cancellationToken);
        if (candidate?.ArchiveId != archiveId) throw new CandidateNotFoundException(candidateId);
        var ingestion = await session.LoadAsync<IngestionRecord>(archiveId, cancellationToken)
            ?? throw new SourceCatalogueIncompleteException(archiveId);
        var id = AcceptedReviewRequest.RequestId(archiveId, candidateId);
        var normalizedReviewer = reviewer.Trim();
        var hash = AcceptedWorkIdentity.Hash(new { archiveId, candidateId, decision, reviewer = normalizedReviewer });
        var existing = await session.LoadAsync<AcceptedReviewRequest>(id, cancellationToken);
        if (existing is not null)
        {
            if (existing.PayloadSha256 != hash) throw new AcceptedWorkConflictException(id);
            if (existing.State == AcceptedWorkState.Pending)
            {
                await DurableJobQueue.EnqueueAsync(session, DurableJob.ForReview(existing), cancellationToken);
                await session.SaveChangesAsync(cancellationToken);
            }
            return existing;
        }
        if (candidate.ReviewDecision != ReviewDecision.Pending
            && (candidate.ReviewDecision != decision || candidate.ReviewedBy != normalizedReviewer))
            throw new ReviewConflictException(candidateId, candidate.ReviewDecision);
        var history = await session.LoadAsync<ReviewHistory>(candidateId + ":review", cancellationToken);
        var alreadyApplied = candidate.ReviewDecision != ReviewDecision.Pending
            && history is not null && history.ArchiveId == archiveId
            && history.Decision == decision && history.Reviewer == normalizedReviewer;
        if (candidate.ReviewDecision != ReviewDecision.Pending && !alreadyApplied)
            throw new AcceptedWorkConflictException(id);
        var request = new AcceptedReviewRequest
        {
            Id = id,
            Generation = await NextGenerationAsync(session, cancellationToken),
            Project = candidate.Project,
            ArchiveId = archiveId,
            CandidateId = candidateId,
            Decision = decision,
            Reviewer = normalizedReviewer,
            WorkflowInstanceId = ingestion.WorkflowInstanceId,
            WorkflowVersion = ingestion.WorkflowInstanceId.StartsWith("ingest-v2-", StringComparison.Ordinal) ? 2
                : ingestion.WorkflowInstanceId.StartsWith("ingest-", StringComparison.Ordinal) ? 1 : 0,
            PayloadSha256 = hash,
            AcceptedAtUtc = DateTimeOffset.UtcNow,
            State = alreadyApplied ? AcceptedWorkState.Applied : AcceptedWorkState.Pending
        };
        session.Insert(request);
        if (request.State == AcceptedWorkState.Pending)
            await DurableJobQueue.EnqueueAsync(session, DurableJob.ForReview(request), cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
        return request;
    }

    public async Task<AcceptedMaintenanceRequest> AcceptMaintenanceAsync(
        string memoryId, string project, string attemptId, int maxItems, CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        await using var session = store.LightweightSession();
        await BeginCaptureAsync(session, cancellationToken);
        var memory = await session.LoadAsync<AgentMemoryRecord>(memoryId, cancellationToken)
            ?? throw new MemoryNotFoundException(memoryId);
        if (!string.Equals(memory.Project, scope.Key, StringComparison.Ordinal)) throw new MemoryScopeConflictException(memoryId, scope.Key);
        var request = await CaptureMaintenanceAsync(session, memory, attemptId, maxItems, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
        return request;
    }

    internal static async Task<AcceptedMaintenanceRequest> CaptureMaintenanceAsync(
        IDocumentSession session, AgentMemoryRecord memory, string attemptId, int maxItems, CancellationToken cancellationToken)
    {
        if (maxItems is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maxItems));
        _ = MemoryMaintenanceAttempt.Key(attemptId);
        attemptId = attemptId.Trim();
        var id = AcceptedMaintenanceRequest.RequestId(memory.Id, attemptId);
        var hash = AcceptedWorkIdentity.Hash(new { memory.Id, memory.Project, attemptId, maxItems, workflowVersion = 2 });
        var existing = await session.LoadAsync<AcceptedMaintenanceRequest>(id, cancellationToken);
        if (existing is not null)
        {
            if (existing.PayloadSha256 != hash || existing.State == AcceptedWorkState.Conflict)
                throw new AcceptedWorkConflictException(id);
            if (existing.State == AcceptedWorkState.Pending)
                await DurableJobQueue.EnqueueAsync(session, DurableJob.ForMaintenance(existing), cancellationToken);
            return existing;
        }
        var request = new AcceptedMaintenanceRequest
        {
            Id = id,
            Generation = await NextGenerationAsync(session, cancellationToken),
            Project = memory.Project,
            MemoryId = memory.Id,
            AttemptId = attemptId,
            MaxItems = maxItems,
            WorkflowVersion = 2,
            PayloadSha256 = hash,
            AcceptedAtUtc = DateTimeOffset.UtcNow
        };
        // A pre-ledger run is evidence of an immutable attempt, not permission to reuse
        // its identity with a new budget. Check both phases before accepting the receipt.
        var curator = await session.LoadAsync<MemoryMaintenanceRun>(request.CuratorRunId, cancellationToken);
        var verifier = await session.LoadAsync<MemoryMaintenanceRun>(request.VerifierRunId, cancellationToken);
        if (curator is not null && !Matches(curator, request, MaintenanceRole.Curator)
            || verifier is not null && !Matches(verifier, request, MaintenanceRole.Verifier))
            throw new AcceptedWorkConflictException(id);
        if (curator is not null && verifier is not null)
            request = request with { State = AcceptedWorkState.Applied };
        session.Insert(request);
        if (request.State == AcceptedWorkState.Pending)
            await DurableJobQueue.EnqueueAsync(session, DurableJob.ForMaintenance(request), cancellationToken);
        return request;
    }

    private static bool Matches(MemoryMaintenanceRun run, AcceptedMaintenanceRequest request, MaintenanceRole role) =>
        run.Project == request.Project && run.MaxItems == request.MaxItems && run.Role == role;

    internal static async Task CompleteMaintenancePhaseAsync(
        IDocumentSession session, MemoryMaintenanceRun completed, CancellationToken cancellationToken)
    {
        if (completed.Role is not (MaintenanceRole.Curator or MaintenanceRole.Verifier)) return;
        var prefix = completed.Role == MaintenanceRole.Curator ? "curator-" : "verifier-";
        if (!completed.Id.StartsWith(prefix, StringComparison.Ordinal)) return;
        var request = await session.LoadAsync<AcceptedMaintenanceRequest>("maintenance-" + completed.Id[prefix.Length..], cancellationToken);
        if (request is not null && request.State == AcceptedWorkState.Pending
            && request.WorkflowVersion == 2 && request.Project == completed.Project && completed.MaxItems == request.MaxItems)
        {
            var counterpartId = completed.Role == MaintenanceRole.Curator ? request.VerifierRunId : request.CuratorRunId;
            var counterpart = await session.LoadAsync<MemoryMaintenanceRun>(counterpartId, cancellationToken);
            if (counterpart?.Project == request.Project && counterpart.MaxItems == request.MaxItems
                && counterpart.Role == (completed.Role == MaintenanceRole.Curator ? MaintenanceRole.Verifier : MaintenanceRole.Curator))
                session.Store(request with { State = AcceptedWorkState.Applied });
        }
    }

    public async Task<AcceptedWorkBatch> ReadBatchAsync(
        string project, int maxItems, long afterGeneration, long? cutoffGeneration, CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        if (maxItems is < 1 or > 100 || afterGeneration < 0) throw new ArgumentOutOfRangeException(nameof(maxItems));
        await using var session = store.LightweightSession();
        await BeginCaptureAsync(session, cancellationToken);
        var generation = (await session.LoadAsync<AcceptedWorkGeneration>("capture", cancellationToken))?.Value ?? 0;
        var cutoff = cutoffGeneration ?? generation;
        if (cutoff < afterGeneration || cutoff > generation) throw new ArgumentOutOfRangeException(nameof(cutoffGeneration));
        var reviews = await session.Query<AcceptedReviewRequest>()
            .Where(request => request.Project == scope.Key && request.State == AcceptedWorkState.Pending
                && request.Generation > afterGeneration && request.Generation <= cutoff)
            .OrderBy(request => request.Generation).Take(maxItems).ToListAsync(cancellationToken);
        var maintenance = await session.Query<AcceptedMaintenanceRequest>()
            .Where(request => request.Project == scope.Key && request.State == AcceptedWorkState.Pending
                && request.Generation > afterGeneration && request.Generation <= cutoff)
            .OrderBy(request => request.Generation).Take(maxItems).ToListAsync(cancellationToken);
        return new AcceptedWorkBatch(generation, cutoff, reviews, maintenance);
    }

    public async Task<AcceptedWorkCounts> CountAsync(string project, long cutoff, long after, CancellationToken cancellationToken)
    {
        var scope = MemoryScope.Parse(project);
        await using var session = store.LightweightSession();
        await BeginCaptureAsync(session, cancellationToken);
        var generation = (await session.LoadAsync<AcceptedWorkGeneration>("capture", cancellationToken))?.Value ?? 0;
        var reviews = session.Query<AcceptedReviewRequest>().Where(request => request.Project == scope.Key
            && request.State == AcceptedWorkState.Pending && request.Generation <= cutoff);
        var maintenance = session.Query<AcceptedMaintenanceRequest>().Where(request => request.Project == scope.Key
            && request.State == AcceptedWorkState.Pending && request.Generation <= cutoff);
        return new AcceptedWorkCounts(generation,
            await reviews.CountAsync(cancellationToken) + await maintenance.CountAsync(cancellationToken),
            await reviews.Where(request => request.Generation > after).CountAsync(cancellationToken)
                + await maintenance.Where(request => request.Generation > after).CountAsync(cancellationToken),
            await session.Query<AcceptedReviewRequest>().Where(request => request.Project == scope.Key
                && request.Generation <= cutoff && request.State == AcceptedWorkState.Conflict).CountAsync(cancellationToken)
                + await session.Query<AcceptedMaintenanceRequest>().Where(request => request.Project == scope.Key
                    && request.Generation <= cutoff && request.State == AcceptedWorkState.Conflict).CountAsync(cancellationToken));
    }

    public async Task<AcceptedMaintenanceRequest?> ReconcileMaintenanceAsync(string requestId, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await BeginCaptureAsync(session, cancellationToken);
        var request = await session.LoadAsync<AcceptedMaintenanceRequest>(requestId, cancellationToken);
        if (request is null || request.State != AcceptedWorkState.Pending || request.WorkflowVersion != 2) return request;
        var curator = await session.LoadAsync<MemoryMaintenanceRun>(request.CuratorRunId, cancellationToken);
        var verifier = await session.LoadAsync<MemoryMaintenanceRun>(request.VerifierRunId, cancellationToken);
        if (curator is not null && !Matches(curator, request, MaintenanceRole.Curator)
            || verifier is not null && !Matches(verifier, request, MaintenanceRole.Verifier))
            request = request with { State = AcceptedWorkState.Conflict };
        else if (curator is not null && verifier is not null)
            request = request with { State = AcceptedWorkState.Applied };
        if (request.State != AcceptedWorkState.Pending)
        {
            session.Store(request);
            await session.SaveChangesAsync(cancellationToken);
        }
        return request;
    }

    public async Task<AcceptedReviewRequest?> ReconcileReviewAsync(string archiveId, string candidateId, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await WorkbenchRepository.AcquireSourceLifecycleLockAsync(session, archiveId, cancellationToken);
        await LockCaptureAsync(session, cancellationToken);
        var request = await session.LoadAsync<AcceptedReviewRequest>(AcceptedReviewRequest.RequestId(archiveId, candidateId), cancellationToken);
        if (request is null || request.State != AcceptedWorkState.Pending) return request;
        if (await session.LoadAsync<SourceDeletionRecord>(archiveId, cancellationToken) is not null)
        {
            request = request with { State = AcceptedWorkState.Obsolete, Reviewer = null, Decision = null };
        }
        else
        {
            var candidate = await session.LoadAsync<KnowledgeCandidate>(candidateId, cancellationToken);
            var history = await session.LoadAsync<ReviewHistory>(candidateId + ":review", cancellationToken);
            if (candidate?.ReviewDecision == ReviewDecision.Pending || candidate is null) return request;
            request = request with
            {
                State = candidate.ArchiveId == archiveId
                && candidate.ReviewDecision == request.Decision && candidate.ReviewedBy == request.Reviewer
                && history is not null && history.Decision == request.Decision && history.Reviewer == request.Reviewer
                    ? AcceptedWorkState.Applied : AcceptedWorkState.Conflict
            };
        }
        session.Store(request);
        await session.SaveChangesAsync(cancellationToken);
        return request;
    }
}
