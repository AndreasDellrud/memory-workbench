using Dapr.Client;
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
    DaprClient daprClient,
    AcceptedWorkRepository acceptedWork)
{
    private const string WorkerAppId = "memory-workbench-worker";
    private const string InitialSubmissionAttemptId = "submission";
    public const int DefaultMaintenanceBudget = 100;

    public async Task<AgentMemorySubmissionOutcome> SubmitAsync(
        AgentMemorySubmission submission,
        CancellationToken cancellationToken)
    {
        Validate(submission);
        var stored = await repository.SubmitAsync(submission, DateTimeOffset.UtcNow, cancellationToken);
        return await ScheduleAsync(
            stored.Memory,
            stored.Created,
            DefaultMaintenanceBudget,
            InitialSubmissionAttemptId,
            cancellationToken);
    }

    public Task<AgentMemorySubmissionOutcome> RetryMaintenanceAsync(
        AgentMemoryRecord memory,
        int maxItems,
        string attemptId,
        CancellationToken cancellationToken)
    {
        if (maxItems is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems), "Maintenance max items must be between 1 and 1000.");
        }

        _ = MemoryMaintenanceAttempt.Key(attemptId);

        return ScheduleAsync(memory, false, maxItems, attemptId, cancellationToken);
    }

    private async Task<AgentMemorySubmissionOutcome> ScheduleAsync(
        AgentMemoryRecord memory,
        bool created,
        int maxItems,
        string attemptId,
        CancellationToken cancellationToken)
    {
        var workflowInstanceId = $"maintain-v2-{memory.Id}-{MemoryMaintenanceAttempt.Key(attemptId)}";
        await acceptedWork.AcceptMaintenanceAsync(memory.Id, memory.Project, attemptId, maxItems, cancellationToken);
        try
        {
            var scheduled = await daprClient.InvokeMethodAsync<MemoryMaintenanceScheduleRequest, MemoryMaintenanceScheduleResponse>(
                HttpMethod.Post,
                WorkerAppId,
                $"internal/memory/{memory.Id}/schedule",
                new MemoryMaintenanceScheduleRequest(memory.Project, maxItems, attemptId.Trim()),
                cancellationToken);
            return new AgentMemorySubmissionOutcome(
                memory,
                created,
                true,
                scheduled.WorkflowInstanceId,
                scheduled.WorkflowStatus,
                null);
        }
        catch (Exception exception)
        {
            return new AgentMemorySubmissionOutcome(
                memory,
                created,
                false,
                workflowInstanceId,
                null,
                exception.Message);
        }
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

internal sealed record MemoryMaintenanceScheduleRequest(string Project, int MaxItems, string AttemptId);
internal sealed record MemoryMaintenanceScheduleResponse(
    string MemoryId,
    string WorkflowInstanceId,
    bool WorkflowExists,
    string WorkflowStatus,
    int MaxItems);
