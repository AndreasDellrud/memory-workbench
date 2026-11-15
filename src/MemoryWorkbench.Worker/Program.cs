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
builder.Services.AddSingleton<SourceParserDispatcher>();
builder.Services.AddSingleton<FixtureCandidateExtractor>();
builder.Services.AddSingleton<MemoryMaintenancePlanner>();
builder.Services.AddSingleton<IVerificationEvidenceReader, AuthorizedSyntheticVerificationEvidenceReader>();
builder.Services.AddTransient<MemoryMaintenanceExecutor>();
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
app.MapGet("/health", () => Results.Ok(new { status = "ready", appId }));

app.MapPost("/internal/memory/{memoryId}/schedule", async (
    string memoryId,
    MemoryMaintenanceScheduleRequest request,
    AgentMemoryRepository repository,
    DaprWorkflowClient workflowClient,
    CancellationToken cancellationToken) =>
{
    if (request.MaxItems is < 1 or > 1000
        || string.IsNullOrWhiteSpace(request.Project)
        || string.IsNullOrWhiteSpace(request.AttemptId)
        || request.AttemptId.Length > MemoryMaintenanceAttempt.MaximumAttemptIdLength)
    {
        return Results.BadRequest(new
        {
            error = $"An exact project, attempt id up to {MemoryMaintenanceAttempt.MaximumAttemptIdLength} characters, and maintenance budget from 1 to 1000 are required."
        });
    }

    var memory = await repository.GetAsync(memoryId, cancellationToken);
    if (memory is null || !string.Equals(memory.Project, request.Project.Trim(), StringComparison.Ordinal))
    {
        return Results.NotFound(new { error = "Memory was not found in the exact project scope." });
    }

    var workflowInstanceId = $"maintain-v2-{memory.Id}-{MemoryMaintenanceAttempt.Key(request.AttemptId)}";
    var state = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId);
    var recoveredTerminalWorkflow = false;
    if (state?.RuntimeStatus is WorkflowRuntimeStatus.Failed or WorkflowRuntimeStatus.Terminated)
    {
        try
        {
            await workflowClient.PurgeInstanceAsync(workflowInstanceId, cancellationToken);
            state = null;
            recoveredTerminalWorkflow = true;
        }
        catch
        {
            state = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId);
            if (state?.RuntimeStatus is WorkflowRuntimeStatus.Failed or WorkflowRuntimeStatus.Terminated)
            {
                throw;
            }
        }
    }

    if (state is null)
    {
        try
        {
            await workflowClient.ScheduleNewWorkflowAsync(
                MemoryMaintenanceWorkflowV2.WorkflowName,
                workflowInstanceId,
                new MemoryMaintenanceWorkflowV2Input(
                    memory.Id,
                    memory.Project,
                    request.MaxItems,
                    request.AttemptId.Trim()));
        }
        catch (Exception exception)
        {
            var afterFailure = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId);
            if (afterFailure is null)
            {
                throw new InvalidOperationException("The maintenance workflow could not be scheduled.", exception);
            }
        }
    }

    var current = await TryGetWorkflowStateAsync(workflowClient, workflowInstanceId)
        ?? throw new InvalidOperationException("The scheduled maintenance workflow could not be found.");
    return Results.Accepted($"/internal/workflows/{workflowInstanceId}", new
    {
        memoryId = memory.Id,
        workflowInstanceId,
        workflowExists = current.Exists,
        workflowStatus = current.RuntimeStatus.ToString(),
        recoveredTerminalWorkflow,
        maxItems = request.MaxItems
    });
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
    string archiveId,
    ReviewNotificationRequest request,
    WorkbenchRepository repository,
    DaprWorkflowClient workflowClient,
    CancellationToken cancellationToken) =>
{
    if (request.Decision is not ReviewDecision.Accepted and not ReviewDecision.Rejected
        || string.IsNullOrWhiteSpace(request.CandidateId)
        || request.CandidateId.Length > 256
        || string.IsNullOrWhiteSpace(request.Reviewer)
        || request.Reviewer.Length > 128)
    {
        return Results.BadRequest(new { error = "A valid review decision and reviewer are required." });
    }

    var candidate = await repository.GetCandidateAsync(request.CandidateId, cancellationToken);
    if (candidate is null || candidate.ArchiveId != archiveId)
    {
        return Results.NotFound(new { error = "Candidate was not found in this source archive." });
    }

    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound(new { error = "Source archive was not found." });
    }

    if (candidate.ReviewDecision != ReviewDecision.Pending)
    {
        if (candidate.ReviewDecision != request.Decision)
        {
            return Results.Ok(new ReviewNotificationResponse(false, false, false, candidate.ReviewDecision));
        }

        if (ingestion.WorkflowInstanceId.StartsWith("ingest-v2-", StringComparison.Ordinal))
        {
            return Results.Ok(new ReviewNotificationResponse(false, true, true, candidate.ReviewDecision));
        }

        await workflowClient.RaiseEventAsync(
            ingestion.WorkflowInstanceId,
            MemoryIngestionWorkflow.ReviewEventName,
            new ReviewSignal(candidate.Id, candidate.ReviewDecision),
            cancellationToken);
        return Results.Accepted(
            $"/internal/workflows/{ingestion.WorkflowInstanceId}",
            new ReviewNotificationResponse(true, true, true, candidate.ReviewDecision));
    }

    var isCurrentWorkflow = ingestion.WorkflowInstanceId.StartsWith("ingest-v2-", StringComparison.Ordinal);
    if (isCurrentWorkflow)
    {
        await workflowClient.RaiseEventAsync(
            ingestion.WorkflowInstanceId,
            MemoryIngestionWorkflowV2.ReviewEventName,
            new ReviewDecisionEvent(archiveId, candidate.Id, request.Decision, request.Reviewer.Trim()),
            cancellationToken);

        return Results.Accepted(
            $"/internal/workflows/{ingestion.WorkflowInstanceId}",
            new ReviewNotificationResponse(true, false, false, null));
    }

    // Existing V1 workflow histories cannot be rewritten to add a persistence activity.
    // Keep their sync write-and-signal path so those already-waiting instances can finish.
    try
    {
        await repository.ReviewCandidateAsync(
            archiveId, candidate.Id, request.Decision, request.Reviewer.Trim(), cancellationToken);
    }
    catch (ReviewConflictException)
    {
        var current = await repository.GetCandidateAsync(candidate.Id, cancellationToken);
        return Results.Ok(new ReviewNotificationResponse(
            false, false, current?.ReviewDecision != ReviewDecision.Pending, current?.ReviewDecision));
    }

    await workflowClient.RaiseEventAsync(
        ingestion.WorkflowInstanceId,
        MemoryIngestionWorkflow.ReviewEventName,
        new ReviewSignal(candidate.Id, request.Decision),
        cancellationToken);

    return Results.Accepted(
        $"/internal/workflows/{ingestion.WorkflowInstanceId}",
        new ReviewNotificationResponse(true, false, true, request.Decision));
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
