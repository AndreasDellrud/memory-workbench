using Aspire.Npgsql;
using Grpc.Core;
using Dapr.Workflow;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Worker;

const string appId = "memory-workbench-worker";

var builder = WebApplication.CreateBuilder(args);
builder.AddNpgsqlDataSource("workbench");
builder.Services.AddWorkbenchPersistence();
builder.Services.AddSingleton<SessionFixtureParser>();
builder.Services.AddSingleton<FixtureCandidateExtractor>();
builder.Services.AddDaprWorkflow(options =>
{
    options.RegisterWorkflow<MemoryIngestionWorkflow>();
    options.RegisterActivity<ExtractSessionActivity>();
    options.RegisterActivity<GetPendingCandidateCountActivity>();
    options.RegisterActivity<MarkReviewedActivity>();
});

var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new { status = "ready", appId }));

app.MapPost("/internal/imports/{archiveId}/schedule", async (
    string archiveId,
    WorkbenchRepository repository,
    DaprWorkflowClient workflowClient,
    CancellationToken cancellationToken) =>
{
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound(new { error = "Source archive was not found." });
    }

    var state = await TryGetWorkflowStateAsync(workflowClient, ingestion.WorkflowInstanceId);
    if (state is null)
    {
        try
        {
            await workflowClient.ScheduleNewWorkflowAsync(
                MemoryIngestionWorkflow.WorkflowName,
                ingestion.WorkflowInstanceId,
                archiveId);
        }
        catch (Exception exception)
        {
            var afterFailure = await TryGetWorkflowStateAsync(workflowClient, ingestion.WorkflowInstanceId);
            if (afterFailure is null)
            {
                throw new InvalidOperationException("The workflow could not be scheduled.", exception);
            }
        }
    }

    var current = await TryGetWorkflowStateAsync(workflowClient, ingestion.WorkflowInstanceId)
        ?? throw new InvalidOperationException("The scheduled workflow could not be found.");
    return Results.Accepted($"/internal/workflows/{ingestion.WorkflowInstanceId}", new
    {
        archiveId,
        workflowInstanceId = ingestion.WorkflowInstanceId,
        workflowExists = current.Exists,
        workflowStatus = current.RuntimeStatus.ToString()
    });
});

app.MapPost("/internal/imports/{archiveId}/review-notification", async (
    string archiveId,
    ReviewSignal signal,
    WorkbenchRepository repository,
    DaprWorkflowClient workflowClient,
    CancellationToken cancellationToken) =>
{
    var candidate = await repository.GetCandidateAsync(signal.CandidateId, cancellationToken);
    if (candidate is null || candidate.ArchiveId != archiveId)
    {
        return Results.NotFound(new { error = "Candidate was not found in this source archive." });
    }

    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound(new { error = "Source archive was not found." });
    }

    await workflowClient.RaiseEventAsync(
        ingestion.WorkflowInstanceId,
        MemoryIngestionWorkflow.ReviewEventName,
        signal,
        cancellationToken);

    return Results.Accepted($"/internal/workflows/{ingestion.WorkflowInstanceId}");
});

app.MapGet("/internal/workflows/{workflowInstanceId}", async (
    string workflowInstanceId,
    DaprWorkflowClient workflowClient) =>
{
    var state = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId, getInputsAndOutputs: true);
    return state is null
        ? Results.NotFound(new { exists = false, status = "NotScheduled" })
        : Results.Ok(new
        {
            state.Exists,
            status = state.RuntimeStatus.ToString(),
            state.CreatedAt,
            state.LastUpdatedAt,
            failure = state.FailureDetails?.ErrorMessage
        });
});

app.Run();

static async Task<WorkflowState?> TryGetWorkflowStateAsync(
    DaprWorkflowClient workflowClient,
    string workflowInstanceId,
    bool getInputsAndOutputs = false)
{
    try
    {
        return await workflowClient.GetWorkflowStateAsync(workflowInstanceId, getInputsAndOutputs);
    }
    catch (RpcException exception) when (
        exception.StatusCode == StatusCode.Unknown
        && exception.Status.Detail.Contains("no such instance exists", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }
}
