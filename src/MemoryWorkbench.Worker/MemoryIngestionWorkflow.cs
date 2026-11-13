using Dapr.Workflow;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Worker;

public sealed class MemoryIngestionWorkflow : Workflow<string, string>
{
    public const string WorkflowName = nameof(MemoryIngestionWorkflow);
    public const string ReviewEventName = "candidate-reviewed";

    public override async Task<string> RunAsync(WorkflowContext context, string archiveId)
    {
        var extractedCount = await context.CallActivityAsync<int>(nameof(ExtractSessionActivity), archiveId);
        if (extractedCount < 0)
        {
            return "The archived source was rejected during parsing.";
        }

        var pendingCount = await context.CallActivityAsync<int>(nameof(GetPendingCandidateCountActivity), archiveId);

        while (pendingCount > 0)
        {
            await context.WaitForExternalEventAsync<ReviewSignal>(ReviewEventName);
            pendingCount = await context.CallActivityAsync<int>(nameof(GetPendingCandidateCountActivity), archiveId);
        }

        await context.CallActivityAsync(nameof(MarkReviewedActivity), archiveId);
        return "All extracted candidates have a review decision.";
    }
}

public sealed class MemoryIngestionWorkflowV2 : Workflow<string, string>
{
    public const string WorkflowName = nameof(MemoryIngestionWorkflowV2);
    public const string ReviewEventName = "candidate-reviewed";

    public override async Task<string> RunAsync(WorkflowContext context, string archiveId)
    {
        var extractedCount = await context.CallActivityAsync<int>(nameof(ExtractSessionActivity), archiveId);
        if (extractedCount < 0)
        {
            return "The archived source was rejected during parsing.";
        }

        var pendingCount = await context.CallActivityAsync<int>(nameof(GetPendingCandidateCountActivity), archiveId);

        while (pendingCount > 0)
        {
            var review = await context.WaitForExternalEventAsync<ReviewDecisionEvent>(ReviewEventName);
            await context.CallActivityAsync(nameof(ApplyReviewDecisionActivity), review);
            pendingCount = await context.CallActivityAsync<int>(nameof(GetPendingCandidateCountActivity), archiveId);
        }

        await context.CallActivityAsync(nameof(MarkReviewedActivity), archiveId);
        return "All extracted candidates have a review decision.";
    }
}

public sealed class ExtractSessionActivity(
    WorkbenchRepository repository,
    SourceParserDispatcher parser,
    FixtureCandidateExtractor extractor)
    : WorkflowActivity<string, int>
{
    public override async Task<int> RunAsync(WorkflowActivityContext context, string archiveId)
    {
        await repository.SetProcessingAsync(archiveId, CancellationToken.None);
        var archive = await repository.GetArchiveAsync(archiveId, CancellationToken.None)
            ?? throw new InvalidOperationException($"Archived source '{archiveId}' was not found.");

        try
        {
            var source = parser.Parse(archive.FileName, archive.OriginalBytes);
            var candidates = extractor.Extract(source, archiveId);
            await repository.StoreCandidatesAsync(archiveId, source, candidates, CancellationToken.None);
            return candidates.Count;
        }
        catch (SourceFormatException exception)
        {
            await repository.SetFailedAsync(archiveId, exception.Message, CancellationToken.None);
            return -1;
        }
    }
}

public sealed class GetPendingCandidateCountActivity(WorkbenchRepository repository)
    : WorkflowActivity<string, int>
{
    public override Task<int> RunAsync(WorkflowActivityContext context, string archiveId) =>
        repository.GetPendingCandidateCountAsync(archiveId, CancellationToken.None);
}

public sealed class ApplyReviewDecisionActivity(WorkbenchRepository repository)
    : WorkflowActivity<ReviewDecisionEvent, bool>
{
    public override async Task<bool> RunAsync(WorkflowActivityContext context, ReviewDecisionEvent review)
    {
        try
        {
            await repository.ReviewCandidateAsync(
                review.ArchiveId,
                review.CandidateId,
                review.Decision,
                review.Reviewer,
                CancellationToken.None);
            return true;
        }
        catch (ReviewConflictException)
        {
            // A competing decision may win after the API precheck; the workflow must
            // still recount pending candidates and complete consistently.
            return false;
        }
    }
}

public sealed class MarkReviewedActivity(WorkbenchRepository repository)
    : WorkflowActivity<string, string>
{
    public override async Task<string> RunAsync(WorkflowActivityContext context, string archiveId)
    {
        await repository.SetReviewedAsync(archiveId, CancellationToken.None);
        return "Reviewed";
    }
}
