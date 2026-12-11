using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api.Jobs;

public sealed class DurableJobProcessor(
    WorkbenchRepository sources,
    AgentMemoryRepository memories,
    AcceptedWorkRepository requests,
    MemoryMaintenanceExecutor maintenance,
    SourceParserDispatcher parser,
    FixtureCandidateExtractor extractor)
{
    public Task ExecuteAsync(DurableJob job, CancellationToken cancellationToken) => job.Kind switch
    {
        DurableJobKind.Ingestion => sources.ProcessIngestionAsync(job.TargetId, parser, extractor, cancellationToken),
        DurableJobKind.Maintenance => RunMaintenanceAsync(job.TargetId, cancellationToken),
        DurableJobKind.TagBackfill => maintenance.RunAsync(job.Id, job.TargetId, MaintenanceRole.TagBackfill,
            job.MaxItems ?? throw new InvalidOperationException("The tag backfill budget is missing."), null, cancellationToken),
        DurableJobKind.VerifyScope => maintenance.RunAsync(job.Id, job.TargetId, MaintenanceRole.Verifier,
            job.MaxItems ?? throw new InvalidOperationException("The scope verification budget is missing."),
            null, cancellationToken, verifyScope: true),
        DurableJobKind.Review => ApplyReviewAsync(job.TargetId, cancellationToken),
        _ => throw new InvalidOperationException("The job kind is unsupported.")
    };

    private async Task RunMaintenanceAsync(string requestId, CancellationToken cancellationToken)
    {
        var request = await requests.ReconcileMaintenanceAsync(requestId, cancellationToken)
            ?? throw new InvalidOperationException("The maintenance receipt is missing.");
        if (request.State == AcceptedWorkState.Applied) return;
        if (request.State != AcceptedWorkState.Pending || request.WorkflowVersion != 2)
            throw new InvalidOperationException("The maintenance receipt is conflicted or unsupported.");

        var memory = await memories.GetAsync(request.MemoryId, cancellationToken);
        if (memory?.Project != request.Project) throw new MemoryNotFoundException(request.MemoryId);

        await maintenance.RunAsync(request.CuratorRunId, request.Project, MaintenanceRole.Curator,
            request.MaxItems, request.MemoryId, cancellationToken);
        await maintenance.RunAsync(request.VerifierRunId, request.Project, MaintenanceRole.Verifier,
            request.MaxItems, request.MemoryId, cancellationToken);
    }

    private async Task ApplyReviewAsync(string requestId, CancellationToken cancellationToken)
    {
        var receipt = await requests.GetReviewAsync(requestId, cancellationToken)
            ?? throw new InvalidOperationException("The review receipt is missing.");
        var request = await requests.ReconcileReviewAsync(receipt.ArchiveId, receipt.CandidateId, cancellationToken);
        if (request?.State is AcceptedWorkState.Applied or AcceptedWorkState.Obsolete) return;
        if (request is not { State: AcceptedWorkState.Pending, Decision: { } decision, Reviewer: { } reviewer })
            throw new InvalidOperationException("The review receipt is conflicted or incomplete.");

        try
        {
            await sources.ReviewCandidateAsync(request.ArchiveId, request.CandidateId, decision, reviewer, cancellationToken);
        }
        catch (SourcePreviouslyDeletedException)
        {
            await requests.ReconcileReviewAsync(request.ArchiveId, request.CandidateId, cancellationToken);
        }
    }
}
