using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api.Jobs;

public sealed record AcceptedWorkDispatch(string WorkflowStatus);

public interface IAcceptedWorkWorkflowGateway
{
    Task<AcceptedWorkDispatch> DispatchReviewAsync(AcceptedReviewRequest request, CancellationToken cancellationToken);
    Task<AcceptedWorkDispatch> DispatchMaintenanceAsync(AcceptedMaintenanceRequest request, CancellationToken cancellationToken);
}

internal sealed class PostgresAcceptedWorkGateway(DurableJobQueue queue, AgentMemoryRepository memories)
    : IAcceptedWorkWorkflowGateway
{
    public async Task<AcceptedWorkDispatch> DispatchReviewAsync(AcceptedReviewRequest request, CancellationToken cancellationToken)
    {
        await queue.EnqueuePendingReviewAsync(request.Id, cancellationToken);
        return new("Queued");
    }

    public async Task<AcceptedWorkDispatch> DispatchMaintenanceAsync(AcceptedMaintenanceRequest request, CancellationToken cancellationToken)
    {
        var memory = await memories.GetAsync(request.MemoryId, cancellationToken);
        if (memory?.Project != request.Project) throw new MemoryNotFoundException(request.MemoryId);

        await queue.EnqueuePendingMaintenanceAsync(request.Id, cancellationToken);
        return new("Queued");
    }
}

public sealed class UnsupportedAcceptedWorkException(string requestId)
    : Exception($"Request '{requestId}' uses an unsupported workflow contract.");
