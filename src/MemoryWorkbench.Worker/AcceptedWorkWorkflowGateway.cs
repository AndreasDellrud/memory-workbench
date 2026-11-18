using Dapr.Workflow;
using Grpc.Core;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Worker;

public sealed record AcceptedWorkDispatch(string WorkflowStatus, bool RecoveredTerminalWorkflow = false);

/// <summary>The runtime boundary; returning from dispatch does not establish database application.</summary>
public interface IAcceptedWorkWorkflowGateway
{
    Task<AcceptedWorkDispatch> DispatchReviewAsync(AcceptedReviewRequest request, CancellationToken cancellationToken);
    Task<AcceptedWorkDispatch> DispatchMaintenanceAsync(AcceptedMaintenanceRequest request, CancellationToken cancellationToken);
}

public sealed class DaprAcceptedWorkWorkflowGateway(
    DaprWorkflowClient client, WorkbenchRepository sources, AgentMemoryRepository memories, AcceptedWorkRepository requests)
    : IAcceptedWorkWorkflowGateway
{
    public async Task<AcceptedWorkDispatch> DispatchReviewAsync(AcceptedReviewRequest request, CancellationToken cancellationToken)
    {
        if (request.WorkflowVersion is not 1 and not 2 || request.Decision is null || request.Reviewer is null)
            throw new UnsupportedAcceptedWorkException(request.Id);
        // V1 persisted before signaling. Keep that activity/history contract intact.
        if (request.WorkflowVersion == 1)
            await sources.ReviewCandidateAsync(request.ArchiveId, request.CandidateId, request.Decision.Value, request.Reviewer, cancellationToken);
        WorkflowState? state;
        await using (var lease = await sources.AcquireSourceLifecycleLeaseAsync(request.ArchiveId, cancellationToken))
        {
            if (lease.Ingestion is null)
            {
                if (await sources.GetSourceDeletionAsync(request.ArchiveId, cancellationToken) is not null)
                    throw new SourcePreviouslyDeletedException(request.ArchiveId);
                throw new CandidateNotFoundException(request.CandidateId);
            }
            if (lease.Ingestion.WorkflowInstanceId != request.WorkflowInstanceId)
                throw new UnsupportedAcceptedWorkException(request.Id);
            state = await StateAsync(request.WorkflowInstanceId);
            ValidateReviewInput(request, state);
            if (state?.RuntimeStatus is WorkflowRuntimeStatus.Failed or WorkflowRuntimeStatus.Terminated)
            {
                await client.PurgeInstanceAsync(request.WorkflowInstanceId, cancellationToken);
                state = null;
            }
            if (state is null)
            {
                var name = request.WorkflowVersion == 2 ? MemoryIngestionWorkflowV2.WorkflowName : MemoryIngestionWorkflow.WorkflowName;
                try { await client.ScheduleNewWorkflowAsync(name, request.WorkflowInstanceId, request.ArchiveId); }
                catch
                {
                    if (await StateAsync(request.WorkflowInstanceId) is null) throw;
                }
                state = await StateAsync(request.WorkflowInstanceId);
                ValidateReviewInput(request, state);
            }
            if (state?.RuntimeStatus != WorkflowRuntimeStatus.Completed)
            {
                if (request.WorkflowVersion == 2)
                    await client.RaiseEventAsync(request.WorkflowInstanceId, MemoryIngestionWorkflowV2.ReviewEventName,
                        new ReviewDecisionEvent(request.ArchiveId, request.CandidateId, request.Decision.Value, request.Reviewer), cancellationToken);
                else
                    await client.RaiseEventAsync(request.WorkflowInstanceId, MemoryIngestionWorkflow.ReviewEventName,
                        new ReviewSignal(request.CandidateId, request.Decision.Value), cancellationToken);
                state = await StateAsync(request.WorkflowInstanceId);
                ValidateReviewInput(request, state);
            }
        }
        // Reconciliation takes the source lock in its own transaction; release the
        // scheduling lease first so Completed classification cannot lock itself out.
        if (state?.RuntimeStatus == WorkflowRuntimeStatus.Completed)
        {
            await new AcceptedWorkRuntimeValidation(requests).ReviewAsync(request, state.ReadInputAs<string>(), true, cancellationToken);
            return new AcceptedWorkDispatch("Applied");
        }
        return new AcceptedWorkDispatch(state?.RuntimeStatus.ToString() ?? "Unknown");
    }

    private static void ValidateReviewInput(AcceptedReviewRequest request, WorkflowState? state)
    {
        if (state is not null && state.ReadInputAs<string>() != request.ArchiveId)
            throw new AcceptedWorkRuntimeConflictException(request.Id);
    }

    public async Task<AcceptedWorkDispatch> DispatchMaintenanceAsync(AcceptedMaintenanceRequest request, CancellationToken cancellationToken)
    {
        if (request.WorkflowVersion != 2) throw new UnsupportedAcceptedWorkException(request.Id);
        var memory = await memories.GetAsync(request.MemoryId, cancellationToken);
        if (memory is null || memory.Project != request.Project) throw new MemoryNotFoundException(request.MemoryId);
        if (request.State == AcceptedWorkState.Applied) return new AcceptedWorkDispatch("Applied");
        if (request.State != AcceptedWorkState.Pending) throw new AcceptedWorkRuntimeConflictException(request.Id);
        var state = await StateAsync(request.WorkflowInstanceId);
        if (state is not null)
        {
            if (await new AcceptedWorkRuntimeValidation(requests).MaintenanceAsync(request,
                state.ReadInputAs<MemoryMaintenanceWorkflowV2Input>(), state.RuntimeStatus == WorkflowRuntimeStatus.Completed, cancellationToken))
                return new AcceptedWorkDispatch("Applied");
        }
        var recovered = false;
        if (state?.RuntimeStatus is WorkflowRuntimeStatus.Failed or WorkflowRuntimeStatus.Terminated)
        {
            try
            {
                await client.PurgeInstanceAsync(request.WorkflowInstanceId, cancellationToken);
                state = null;
                recovered = true;
            }
            catch
            {
                state = await StateAsync(request.WorkflowInstanceId);
                if (state?.RuntimeStatus is WorkflowRuntimeStatus.Failed or WorkflowRuntimeStatus.Terminated) throw;
            }
        }
        if (state is null)
        {
            try
            {
                await client.ScheduleNewWorkflowAsync(MemoryMaintenanceWorkflowV2.WorkflowName, request.WorkflowInstanceId,
                    new MemoryMaintenanceWorkflowV2Input(request.MemoryId, request.Project, request.MaxItems, request.AttemptId));
            }
            catch
            {
                if (await StateAsync(request.WorkflowInstanceId) is null) throw;
            }
        }
        var currentState = await StateAsync(request.WorkflowInstanceId);
        if (currentState is not null && await new AcceptedWorkRuntimeValidation(requests).MaintenanceAsync(request,
            currentState.ReadInputAs<MemoryMaintenanceWorkflowV2Input>(), currentState.RuntimeStatus == WorkflowRuntimeStatus.Completed, cancellationToken))
            return new AcceptedWorkDispatch("Applied", recovered);
        return new AcceptedWorkDispatch(currentState?.RuntimeStatus.ToString() ?? "Unknown", recovered);
    }

    private async Task<WorkflowState?> StateAsync(string id)
    {
        try { return await client.GetWorkflowStateAsync(id, getInputsAndOutputs: true); }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.Unknown
            && exception.Status.Detail.Contains("no such instance exists", StringComparison.OrdinalIgnoreCase))
        { return null; }
    }
}

public sealed class UnsupportedAcceptedWorkException(string requestId)
    : Exception($"Request '{requestId}' uses an unsupported workflow contract.");

public sealed class AcceptedWorkRuntimeConflictException(string requestId)
    : Exception($"Runtime payload or missing database effects for request '{requestId}' cannot be established.");

// Runtime completion and PostgreSQL application are different observations. Re-read
// committed effects here because another dispatcher may have completed since capture.
public sealed class AcceptedWorkRuntimeValidation(AcceptedWorkRepository requests)
{
    public async Task<bool> ReviewAsync(AcceptedReviewRequest request, string? input, bool completed, CancellationToken cancellationToken)
    {
        if (input != request.ArchiveId) throw new AcceptedWorkRuntimeConflictException(request.Id);
        if (!completed) return false;
        var current = await requests.ReconcileReviewAsync(request.ArchiveId, request.CandidateId, cancellationToken);
        if (current?.State == AcceptedWorkState.Obsolete) throw new SourcePreviouslyDeletedException(request.ArchiveId);
        if (current?.State == AcceptedWorkState.Applied) return true;
        throw new AcceptedWorkRuntimeConflictException(request.Id);
    }

    public async Task<bool> MaintenanceAsync(AcceptedMaintenanceRequest request, MemoryMaintenanceWorkflowV2Input? input,
        bool completed, CancellationToken cancellationToken)
    {
        if (input is null || input.MemoryId != request.MemoryId || input.Project != request.Project
            || input.AttemptId != request.AttemptId || input.MaxItems != request.MaxItems)
            throw new AcceptedWorkRuntimeConflictException(request.Id);
        if (!completed) return false;
        var current = await requests.ReconcileMaintenanceAsync(request.Id, cancellationToken);
        if (current?.State == AcceptedWorkState.Applied) return true;
        throw new AcceptedWorkRuntimeConflictException(request.Id);
    }
}
