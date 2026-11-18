using MemoryWorkbench.Telemetry;
using System.Net;
using Aspire.Npgsql;
using Grpc.Core;
using Dapr.Workflow;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Worker;

const string appId = "memory-workbench-worker";

var builder = WebApplication.CreateBuilder(args);
builder.AddWorkbenchMetrics(worker: true);
builder.AddNpgsqlDataSource("workbench");
builder.Services.AddWorkbenchPersistence();
builder.Services.AddSingleton<SourceParserDispatcher>();
builder.Services.AddSingleton<FixtureCandidateExtractor>();
builder.Services.AddSingleton<MemoryMaintenancePlanner>();
builder.Services.AddSingleton<IVerificationEvidenceReader, AuthorizedSyntheticVerificationEvidenceReader>();
builder.Services.AddTransient<MemoryMaintenanceExecutor>();
builder.Services.AddScoped<IAcceptedWorkWorkflowGateway, DaprAcceptedWorkWorkflowGateway>();
builder.Services.AddScoped<AcceptedWorkRecovery>();
builder.Services.AddDaprWorkflow(options =>
{
    options.RegisterWorkflow<MemoryIngestionWorkflow>();
    options.RegisterWorkflow<MemoryIngestionWorkflowV2>();
    options.RegisterWorkflow<MemoryMaintenanceWorkflow>();
    options.RegisterWorkflow<MemoryMaintenanceWorkflowV2>();
    options.RegisterActivity<ExtractSessionActivity>();
    options.RegisterActivity<GetPendingCandidateCountActivity>();
    options.RegisterActivity<ApplyReviewDecisionActivity>();
    options.RegisterActivity<MarkReviewedActivity>();
    options.RegisterActivity<RunMemoryMaintenanceActivity>();
    options.RegisterActivity<RunMemoryMaintenanceV2Activity>();
});

var app = builder.Build();
app.UseWorkbenchMetrics();
app.MapGet("/health", () => Results.Ok(new { status = "ready", appId }));

app.MapPost("/internal/memory/{memoryId}/schedule", async (
    string memoryId,
    MemoryMaintenanceScheduleRequest request,
    AcceptedWorkRepository acceptedWork,
    IAcceptedWorkWorkflowGateway gateway,
    CancellationToken cancellationToken) =>
{
    try
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Project);
        var accepted = await acceptedWork.AcceptMaintenanceAsync(memoryId, request.Project.Trim(), request.AttemptId, request.MaxItems, cancellationToken);
        var dispatch = await gateway.DispatchMaintenanceAsync(accepted, cancellationToken);
        return Results.Accepted($"/internal/workflows/{accepted.WorkflowInstanceId}", new
        {
            memoryId,
            workflowInstanceId = accepted.WorkflowInstanceId,
            workflowExists = true,
            workflowStatus = dispatch.WorkflowStatus,
            recoveredTerminalWorkflow = dispatch.RecoveredTerminalWorkflow,
            maxItems = accepted.MaxItems
        });
    }
    catch (AcceptedWorkConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (MemoryNotFoundException) { return Results.NotFound(); }
    catch (MemoryScopeConflictException) { return Results.NotFound(); }
    catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
});

app.MapPost("/internal/recovery/accepted-work", async (
    AcceptedWorkRecoveryCommand command, HttpContext context, AcceptedWorkRecovery recovery, CancellationToken cancellationToken) =>
{
    var address = context.Connection.RemoteIpAddress;
    if (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    try { return Results.Ok(await recovery.RecoverAsync(command, cancellationToken)); }
    catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
});

app.MapPost("/internal/imports/{archiveId}/schedule", async (
    string archiveId,
    WorkbenchRepository repository,
    DaprWorkflowClient workflowClient,
    CancellationToken cancellationToken) =>
{
    await using var sourceLease = await repository.AcquireSourceLifecycleLeaseAsync(archiveId, cancellationToken);
    var ingestion = sourceLease.Ingestion;
    if (ingestion is null)
    {
        return Results.NotFound(new { error = "Source archive was not found." });
    }

    var state = await TryGetWorkflowStateAsync(workflowClient, ingestion.WorkflowInstanceId);
    if (state is null)
    {
        try
        {
            var workflowName = ingestion.WorkflowInstanceId.StartsWith("ingest-v2-", StringComparison.Ordinal)
                ? MemoryIngestionWorkflowV2.WorkflowName
                : MemoryIngestionWorkflow.WorkflowName;
            await workflowClient.ScheduleNewWorkflowAsync(
                workflowName,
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
    string archiveId, ReviewNotificationRequest request, AcceptedWorkRepository acceptedWork,
    IAcceptedWorkWorkflowGateway gateway, CancellationToken cancellationToken) =>
{
    try
    {
        var accepted = await acceptedWork.AcceptReviewAsync(archiveId, request.CandidateId, request.Decision, request.Reviewer, cancellationToken);
        var current = await acceptedWork.ReconcileReviewAsync(archiveId, request.CandidateId, cancellationToken);
        if (current?.State == AcceptedWorkState.Conflict) return Results.Conflict(new { error = "Accepted review has conflicting durable effects." });
        if (current?.State == AcceptedWorkState.Applied && accepted.WorkflowVersion != 1)
            return Results.Ok(new ReviewNotificationResponse(false, true, true, request.Decision));
        await gateway.DispatchReviewAsync(accepted, cancellationToken);
        current = await acceptedWork.ReconcileReviewAsync(archiveId, request.CandidateId, cancellationToken);
        return Results.Accepted($"/internal/workflows/{accepted.WorkflowInstanceId}",
            new ReviewNotificationResponse(true, false, current?.State == AcceptedWorkState.Applied, null));
    }
    catch (AcceptedWorkConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (ReviewConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (CandidateNotFoundException) { return Results.NotFound(); }
    catch (SourcePreviouslyDeletedException) { return Results.StatusCode(StatusCodes.Status410Gone); }
    catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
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

app.MapGet("/internal/workflows/{workflowInstanceId}/deletion-readiness", async (
    string workflowInstanceId,
    DaprWorkflowClient workflowClient) =>
{
    var state = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId);
    var terminal = state?.RuntimeStatus is WorkflowRuntimeStatus.Completed
        or WorkflowRuntimeStatus.Failed
        or WorkflowRuntimeStatus.Terminated;
    return Results.Ok(new WorkflowDeletionReadiness(
        state is not null,
        terminal,
        state?.RuntimeStatus.ToString() ?? "NotScheduled"));
});

app.MapDelete("/internal/workflows/{workflowInstanceId}/retained-state", async (
    string workflowInstanceId,
    DaprWorkflowClient workflowClient,
    CancellationToken cancellationToken) =>
{
    var state = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId);
    if (state is null)
    {
        return Results.Ok(new WorkflowPurgeResponse(false, true));
    }

    if (state.RuntimeStatus is not WorkflowRuntimeStatus.Completed
        and not WorkflowRuntimeStatus.Failed
        and not WorkflowRuntimeStatus.Terminated)
    {
        return Results.Conflict(new
        {
            error = "Only a terminal workflow can have its retained state purged.",
            status = state.RuntimeStatus.ToString()
        });
    }

    var purged = await workflowClient.PurgeInstanceAsync(workflowInstanceId, cancellationToken);
    if (purged)
    {
        return Results.Ok(new WorkflowPurgeResponse(true, false));
    }

    var afterPurge = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId);
    return afterPurge is null
        ? Results.Ok(new WorkflowPurgeResponse(false, true))
        : Results.Problem(
            "The terminal workflow remained after its purge request completed.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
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

internal sealed record ReviewNotificationRequest(string CandidateId, ReviewDecision Decision, string Reviewer);
internal sealed record ReviewNotificationResponse(bool Accepted, bool AlreadyPersisted, bool ReviewPersisted, ReviewDecision? CurrentDecision);
internal sealed record MemoryMaintenanceScheduleRequest(string Project, int MaxItems, string AttemptId);
internal sealed record WorkflowDeletionReadiness(bool Exists, bool Terminal, string Status);
internal sealed record WorkflowPurgeResponse(bool Purged, bool AlreadyAbsent);
