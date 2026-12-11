using System.Text.Json.Serialization;
using Marten;
using MemoryWorkbench.Core;
using Npgsql;

namespace MemoryWorkbench.Persistence;

public enum DurableJobKind { Maintenance, Ingestion, Review, TagBackfill, VerifyScope }

// TargetId identifies the request, source record, or exact scope for an operator maintenance job.
public sealed record DurableJob(string Id, DurableJobKind Kind, string TargetId)
{
    [JsonPropertyName("availableAt")]
    public long AvailableAtUnixMilliseconds { get; init; }
    public int? MaxItems { get; init; }
    public int Failures { get; init; }

    internal static DurableJob ForMaintenance(AcceptedMaintenanceRequest request) =>
        new(request.Id, DurableJobKind.Maintenance, request.Id);

    internal static DurableJob ForReview(AcceptedReviewRequest request) =>
        new(request.Id, DurableJobKind.Review, request.Id);

    internal static DurableJob ForIngestion(string archiveId) =>
        new($"ingestion-{archiveId}", DurableJobKind.Ingestion, archiveId);
}

public sealed class DurableJobQueue(IDocumentStore store)
{
    public Task<string> EnqueueTagBackfillAsync(string scope, int maxItems, CancellationToken cancellationToken) =>
        EnqueueScopeJobAsync(DurableJobKind.TagBackfill, "tag-backfill", scope, maxItems, cancellationToken);

    public Task<string> EnqueueVerifyScopeAsync(string scope, int maxItems, CancellationToken cancellationToken) =>
        EnqueueScopeJobAsync(DurableJobKind.VerifyScope, "verify-scope", scope, maxItems, cancellationToken);

    private async Task<string> EnqueueScopeJobAsync(
        DurableJobKind kind, string prefix, string scope, int maxItems, CancellationToken cancellationToken)
    {
        var scopeKey = MemoryScope.ParseExact(scope, kind == DurableJobKind.VerifyScope ? MemoryScopeKind.Project : null).Key;
        if (maxItems is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(maxItems), "MaxItems must be between 1 and 1000.");

        var id = $"{prefix}-{Guid.NewGuid():N}";
        await using var session = store.LightweightSession();
        session.Insert(new DurableJob(id, kind, scopeKey)
        {
            MaxItems = maxItems,
            AvailableAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        await session.SaveChangesAsync(cancellationToken);
        return id;
    }

    // Producers hold the source or accepted-work lock when checking for a job.
    // A plain read avoids waiting on a worker that needs that same producer lock.
    internal static async Task EnqueueAsync(IDocumentSession session, DurableJob job, CancellationToken cancellationToken)
    {
        if (await session.LoadAsync<DurableJob>(job.Id, cancellationToken) is null)
        {
            session.Insert(job with { AvailableAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        }
    }

    // The row lock is the running claim. PostgreSQL releases it on rollback or
    // disconnect, so a stopped process leaves no lease for the next worker to clear.
    // Handlers can commit checkpoints independently and must tolerate replay.
    public async Task<bool> ProcessNextAsync(
        Func<DurableJob, CancellationToken, Task<bool>> process,
        CancellationToken cancellationToken)
    {
        await store.Storage.Database.EnsureStorageExistsAsync(typeof(DurableJob), cancellationToken);
        await using var session = store.LightweightSession();
        await session.BeginTransactionAsync(cancellationToken);
        using var identifiers = new NpgsqlCommandBuilder();
        var schema = identifiers.QuoteIdentifier(store.Options.DatabaseSchemaName);
        await using var command = session.Connection.CreateCommand();
        command.CommandText = $"""
            select id from {schema}.mt_doc_durablejob
            where (data ->> 'availableAt')::bigint <= (extract(epoch from statement_timestamp()) * 1000)::bigint
            order by (data ->> 'availableAt')::bigint, id
            limit 1 for update skip locked
            """;
        if (await command.ExecuteScalarAsync(cancellationToken) is not string id)
        {
            return false;
        }

        var job = await session.LoadAsync<DurableJob>(id, cancellationToken)
            ?? throw new InvalidOperationException("The locked job could not be loaded.");
        if (await process(job, cancellationToken))
        {
            session.Delete(job);
        }
        else
        {
            var failures = Math.Min(job.Failures + 1, 10);
            var delay = TimeSpan.FromSeconds(Math.Min(1 << failures, 300));
            session.Store(job with
            {
                Failures = failures,
                AvailableAtUnixMilliseconds = (DateTimeOffset.UtcNow + delay).ToUnixTimeMilliseconds()
            });
        }

        await session.SaveChangesAsync(cancellationToken);
        return true;
    }

    // Recover older PostgreSQL catalogues and receipts without recreating work
    // whose intent survived only in the former workflow state store.
    public async Task BackfillAsync(CancellationToken cancellationToken)
    {
        await using var query = store.QuerySession();
        var ingestions = await query.Query<IngestionRecord>()
            .Where(item => item.Status == IngestionStatus.Archived || item.Status == IngestionStatus.Processing
                || item.Status == IngestionStatus.AwaitingReview && item.CandidateCount == 0)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        foreach (var id in ingestions)
        {
            await using var session = store.LightweightSession();
            await WorkbenchRepository.AcquireSourceLifecycleLockAsync(session, id, cancellationToken);
            var ingestion = await session.LoadAsync<IngestionRecord>(id, cancellationToken);
            if (ingestion is not null && WorkbenchRepository.NeedsIngestion(ingestion))
            {
                await EnqueueAsync(session, DurableJob.ForIngestion(id), cancellationToken);
                await session.SaveChangesAsync(cancellationToken);
            }
        }

        var reviews = await query.Query<AcceptedReviewRequest>()
            .Where(item => item.State == AcceptedWorkState.Pending)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        foreach (var id in reviews)
        {
            await EnqueuePendingReviewAsync(id, cancellationToken);
        }

        var maintenance = await query.Query<AcceptedMaintenanceRequest>()
            .Where(item => item.State == AcceptedWorkState.Pending && item.WorkflowVersion == 2)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        foreach (var id in maintenance)
        {
            await EnqueuePendingMaintenanceAsync(id, cancellationToken);
        }
    }

    public async Task EnqueuePendingReviewAsync(string id, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
        var request = await session.LoadAsync<AcceptedReviewRequest>(id, cancellationToken);
        if (request?.State == AcceptedWorkState.Pending)
        {
            await EnqueueAsync(session, DurableJob.ForReview(request), cancellationToken);
            await session.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task EnqueuePendingMaintenanceAsync(string id, CancellationToken cancellationToken)
    {
        await using var session = store.LightweightSession();
        await AcceptedWorkRepository.BeginCaptureAsync(session, cancellationToken);
        var request = await session.LoadAsync<AcceptedMaintenanceRequest>(id, cancellationToken);
        if (request is { State: AcceptedWorkState.Pending, WorkflowVersion: 2 })
        {
            await EnqueueAsync(session, DurableJob.ForMaintenance(request), cancellationToken);
            await session.SaveChangesAsync(cancellationToken);
        }
    }
}
