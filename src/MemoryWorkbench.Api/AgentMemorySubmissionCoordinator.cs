using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api;

public sealed record AgentMemorySubmissionOutcome(
    AgentMemoryRecord Memory,
    bool Created,
    bool MaintenanceQueued,
    string WorkflowInstanceId,
    string? WorkflowStatus,
    string? SchedulingFailure);

public sealed class AgentMemorySubmissionCoordinator(
    AgentMemoryRepository repository,
    AcceptedWorkRepository acceptedWork)
{
    public const int DefaultMaintenanceBudget = AcceptedMaintenanceRequest.DefaultMaxItems;

    public async Task<AgentMemorySubmissionOutcome> SubmitAsync(
        AgentMemorySubmission submission,
        CancellationToken cancellationToken)
    {
        Validate(submission);
        var stored = await repository.SubmitAsync(submission, DateTimeOffset.UtcNow, cancellationToken);
        return new AgentMemorySubmissionOutcome(stored.Memory, stored.Created, true,
            stored.Maintenance.WorkflowInstanceId, stored.Maintenance.State.ToString(), null);
    }

    public async Task<AgentMemorySubmissionOutcome> RetryMaintenanceAsync(
        AgentMemoryRecord memory,
        int maxItems,
        string attemptId,
        CancellationToken cancellationToken)
    {
        var request = await acceptedWork.AcceptMaintenanceAsync(memory.Id, memory.Project, attemptId, maxItems, cancellationToken);
        return new AgentMemorySubmissionOutcome(memory, false, true, request.WorkflowInstanceId, request.State.ToString(), null);
    }

    private static void Validate(AgentMemorySubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var normalized = AgentMemoryFactory.Create(submission, DateTimeOffset.UnixEpoch);
        if (normalized.SubmissionId.Length > 256
            || normalized.Project.Length > 4096
            || normalized.Text.Length > 16_384
            || normalized.SubmittedBy.Length > 256
            || normalized.Evidence.SourceType.Length > 128
            || normalized.Evidence.SourceId.Length > 512
            || normalized.Evidence.Locator.Length > 2048
            || normalized.Uncertainty?.Length > 2048)
        {
            throw new ArgumentException("One or more memory submission fields exceed their bounded size.", nameof(submission));
        }
    }
}
