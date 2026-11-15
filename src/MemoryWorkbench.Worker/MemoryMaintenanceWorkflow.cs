using Dapr.Workflow;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Worker;

public sealed record MemoryMaintenanceWorkflowInput(string MemoryId, string Project, int MaxItems);

public sealed record MemoryMaintenanceWorkflowResult(
    MemoryMaintenanceRun Curator,
    MemoryMaintenanceRun Verifier);

public sealed record MemoryMaintenanceActivityInput(
    string RunId,
    string Project,
    MaintenanceRole Role,
    int MaxItems);

public sealed class MemoryMaintenanceWorkflow
    : Workflow<MemoryMaintenanceWorkflowInput, MemoryMaintenanceWorkflowResult>
{
    public const string WorkflowName = nameof(MemoryMaintenanceWorkflow);

    public override async Task<MemoryMaintenanceWorkflowResult> RunAsync(
        WorkflowContext context,
        MemoryMaintenanceWorkflowInput input)
    {
        var curator = await context.CallActivityAsync<MemoryMaintenanceRun>(
            nameof(RunMemoryMaintenanceActivity),
            new MemoryMaintenanceActivityInput(
                $"curator-{input.MemoryId}",
                input.Project,
                MaintenanceRole.Curator,
                input.MaxItems));
        var verifier = await context.CallActivityAsync<MemoryMaintenanceRun>(
            nameof(RunMemoryMaintenanceActivity),
            new MemoryMaintenanceActivityInput(
                $"verifier-{input.MemoryId}",
                input.Project,
                MaintenanceRole.Verifier,
                input.MaxItems));
        return new MemoryMaintenanceWorkflowResult(curator, verifier);
    }
}

public sealed class RunMemoryMaintenanceActivity(
    AgentMemoryRepository repository,
    MemoryMaintenancePlanner planner)
    : WorkflowActivity<MemoryMaintenanceActivityInput, MemoryMaintenanceRun>
{
    public override Task<MemoryMaintenanceRun> RunAsync(
        WorkflowActivityContext context,
        MemoryMaintenanceActivityInput input) =>
        repository.RunMaintenanceAsync(
            new MemoryMaintenanceCommand(
                input.RunId,
                input.Project,
                input.Role,
                input.MaxItems,
                DateTimeOffset.UtcNow),
            planner,
            CancellationToken.None);
}
