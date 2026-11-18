using MemoryWorkbench.Telemetry;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapr.Client;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using ModelContextProtocol.AspNetCore;

const string workerAppId = "memory-workbench-worker";
const long maximumSourceBytes = 16 * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);
builder.AddWorkbenchMetrics(worker: false);
var companionAccess = new CompanionAccess(builder.Configuration);
builder.AddNpgsqlDataSource("workbench");
builder.Services.AddWorkbenchPersistence();
builder.Services.AddSingleton<SourceParserDispatcher>();
builder.Services.AddSingleton<HandoffComposer>();
builder.Services.AddSingleton<ProjectContextComposer>();
builder.Services.AddScoped<AgentMemorySubmissionCoordinator>();
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools<ProjectContextTools>();
builder.Services.AddAntiforgery();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
if (companionAccess.Restricted)
{
    // Binding errors must not reach Development's exception page, which includes request headers.
    builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
}
builder.Services.AddDaprClient();

var app = builder.Build();
app.UseWorkbenchMetrics();
if (companionAccess.Restricted)
{
    app.UseExceptionHandler(errors => errors.Run(context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Memory-Workbench-Contract"] = CompanionAccess.ContractVersion;
        return context.Response.WriteAsJsonAsync(new { error = "Companion request failed." });
    }));
}
app.Use(companionAccess.InvokeAsync);
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAntiforgery();
app.MapGet("/api/antiforgery", (Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, HttpContext context) =>
    Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
app.MapMcp("/mcp");

app.MapGet("/api/dashboard", async (
    WorkbenchRepository repository,
    DaprClient daprClient,
    CancellationToken cancellationToken) =>
{
    var imports = await repository.GetIngestionsAsync(cancellationToken);
    var rows = await Task.WhenAll(imports.Select(async ingestion => new
    {
        ingestion.ArchiveId,
        ingestion.WorkflowInstanceId,
        ingestion.SourceId,
        ingestion.Project,
        ingestion.SourceFormat,
        ingestion.Synthetic,
        status = ingestion.Status.ToString(),
        ingestion.CandidateCount,
        ingestion.Failure,
        workflow = await TryGetWorkflowStatusAsync(daprClient, ingestion.WorkflowInstanceId, cancellationToken)
    }));
    return Results.Ok(rows);
});

app.MapGet("/api/context", async (
    string? project,
    HttpContext httpContext,
    WorkbenchRepository repository,
    AgentMemoryRepository memoryRepository,
    ProjectContextComposer composer,
    Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(project) || project.Length > 4096)
    {
        return Results.BadRequest(new { error = "An exact source-reported project scope is required." });
    }

    var grant = CompanionAccess.Grant(httpContext);
    if (grant is not null && project != grant.Project)
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var scope = project.Trim();
    int? limit = grant is null ? null : CompanionAccess.MaximumContextRecords + 1;
    var candidatesTask = repository.GetCandidatesForProjectAsync(scope, cancellationToken, limit);
    var memoriesTask = memoryRepository.GetForProjectAsync(scope, cancellationToken, limit);
    await Task.WhenAll(candidatesTask, memoriesTask);
    if (grant is not null && (await candidatesTask).Count + (await memoriesTask).Count > CompanionAccess.MaximumContextRecords)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    if (grant is not null && !CompanionAccess.AllowsContext(grant, await candidatesTask, await memoriesTask))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }
    var context = composer.Compose(scope, await candidatesTask, await memoriesTask);
    if (grant is not null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(context, jsonOptions.Value.SerializerOptions);
        return bytes.Length > CompanionAccess.MaximumContextBytes
            ? Results.StatusCode(StatusCodes.Status413PayloadTooLarge)
            : Results.Bytes(bytes, "application/json");
    }
    return Results.Ok(context);
});

app.MapPost("/api/memory/submissions", async (
    AgentMemorySubmission submission,
    HttpContext httpContext,
    AgentMemoryRepository repository,
    AgentMemorySubmissionCoordinator coordinator,
    CancellationToken cancellationToken) =>
{
    try
    {
        var grant = CompanionAccess.Grant(httpContext);
        if (grant is not null && !await CompanionAccess.AllowsSubmissionAsync(grant, submission, repository, cancellationToken))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var outcome = await coordinator.SubmitAsync(submission, cancellationToken);
        if (grant is not null)
        {
            if (!await CompanionAccess.AllowsMemoryAsync(grant, outcome.Memory, repository, cancellationToken))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            // Dapr exception details can contain internal endpoints and unrelated runtime state.
            outcome = outcome with { SchedulingFailure = outcome.MaintenanceQueued ? null : "Maintenance scheduling unavailable; retry the same submission." };
        }
        return outcome.MaintenanceQueued
            ? Results.Accepted($"/api/memory/{outcome.Memory.Id}", outcome)
            : Results.Json(outcome, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (MemorySubmissionConflictException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
    catch (AcceptedWorkConflictException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});

app.MapGet("/api/memory", async (
    string? project,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(project) || project.Length > 4096)
    {
        return Results.BadRequest(new { error = "An exact project scope is required." });
    }

    return Results.Ok(await repository.GetForProjectAsync(project.Trim(), cancellationToken));
});

app.MapGet("/api/memory/{memoryId}", async (
    string memoryId,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    var memory = await repository.GetAsync(memoryId, cancellationToken);
    return memory is null ? Results.NotFound() : Results.Ok(memory);
});

app.MapGet("/api/memory/{memoryId}/history", async (
    string memoryId,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    var memory = await repository.GetAsync(memoryId, cancellationToken);
    return memory is null
        ? Results.NotFound()
        : Results.Ok(await repository.GetHistoryAsync(memoryId, cancellationToken));
});

app.MapGet("/api/memory-maintenance/runs", async (
    string? project,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(project) || project.Length > 4096)
    {
        return Results.BadRequest(new { error = "An exact project scope is required." });
    }

    return Results.Ok(await repository.GetMaintenanceRunsAsync(project.Trim(), cancellationToken));
});

app.MapGet("/api/memory/{memoryId}/verification-assessments", async (
    string memoryId,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    var memory = await repository.GetAsync(memoryId, cancellationToken);
    return memory is null
        ? Results.NotFound()
        : Results.Ok(await repository.GetVerificationAssessmentsAsync(memoryId, cancellationToken));
});

app.MapPost("/api/memory/{memoryId}/maintenance", async (
    string memoryId,
    MaintenanceRetryRequest request,
    AgentMemoryRepository repository,
    AgentMemorySubmissionCoordinator coordinator,
    CancellationToken cancellationToken) =>
{
    var memory = await repository.GetAsync(memoryId, cancellationToken);
    if (memory is null)
    {
        return Results.NotFound();
    }

    try
    {
        var outcome = await coordinator.RetryMaintenanceAsync(
            memory,
            request.MaxItems,
            request.AttemptId,
            cancellationToken);
        return outcome.MaintenanceQueued
            ? Results.Accepted($"/api/memory/{memory.Id}", outcome)
            : Results.Json(outcome, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (AcceptedWorkConflictException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});

app.MapPost("/api/imports", async (
    IFormFile? source,
    WorkbenchRepository repository,
    DaprClient daprClient,
    CancellationToken cancellationToken) =>
{
    if (source is null || source.Length == 0)
    {
        return Results.BadRequest(new { error = "Choose a non-empty .json or .jsonl source file." });
    }

    if (source.Length > maximumSourceBytes)
    {
        return Results.BadRequest(new { error = $"Source files must be at most {maximumSourceBytes} bytes." });
    }

    await using var memory = new MemoryStream((int)source.Length);
    await source.CopyToAsync(memory, cancellationToken);
    var bytes = memory.ToArray();
    var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
    var archive = new SourceArchive
    {
        Id = hash,
        Sha256 = hash,
        FileName = Path.GetFileName(source.FileName),
        ContentType = string.IsNullOrWhiteSpace(source.ContentType) ? "application/octet-stream" : source.ContentType,
        OriginalBytes = bytes,
        ArchivedAtUtc = DateTimeOffset.UtcNow
    };

    (SourceArchive Archive, IngestionRecord Ingestion, bool Created) stored;
    try
    {
        stored = await repository.ArchiveAsync(archive, cancellationToken);
    }
    catch (SourcePreviouslyDeletedException exception)
    {
        return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status410Gone);
    }

    try
    {
        var schedule = await daprClient.InvokeMethodAsync<ScheduleWorkflowRequest, ScheduleWorkflowResponse>(
            HttpMethod.Post,
            workerAppId,
            $"internal/imports/{hash}/schedule",
            new ScheduleWorkflowRequest(hash),
            cancellationToken);

        if (await repository.GetSourceDeletionAsync(hash, cancellationToken) is not null)
        {
            return Results.Json(new
            {
                error = $"Source '{hash}' was deleted while its duplicate import was being scheduled."
            }, statusCode: StatusCodes.Status410Gone);
        }

        return Results.Accepted($"/api/sources/{hash}/status", new
        {
            archiveId = hash,
            duplicate = !stored.Created,
            originalBytesPreserved = true,
            workflowInstanceId = schedule.WorkflowInstanceId,
            workflowStatus = schedule.WorkflowStatus
        });
    }
    catch (Exception exception)
    {
        if (await repository.GetSourceDeletionAsync(hash, cancellationToken) is not null)
        {
            return Results.Json(new
            {
                error = $"Source '{hash}' was deleted while its duplicate import was being scheduled."
            }, statusCode: StatusCodes.Status410Gone);
        }

        return Results.Json(new
        {
            archiveId = hash,
            duplicate = !stored.Created,
            originalBytesPreserved = true,
            schedulingFailure = exception.Message,
            retry = "Upload the same file again to retry scheduling; its source archive is content-addressed."
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapGet("/api/sources/{archiveId}/status", async (
    string archiveId,
    WorkbenchRepository repository,
    DaprClient daprClient,
    CancellationToken cancellationToken) =>
{
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound();
    }

    return Results.Ok(new
    {
        ingestion.ArchiveId,
        ingestion.WorkflowInstanceId,
        ingestion.SourceId,
        ingestion.Project,
        ingestion.SourceFormat,
        ingestion.Synthetic,
        status = ingestion.Status.ToString(),
        ingestion.CandidateCount,
        ingestion.Failure,
        workflow = await TryGetWorkflowStatusAsync(daprClient, ingestion.WorkflowInstanceId, cancellationToken)
    });
});

app.MapGet("/api/sources/{archiveId}/candidates", async (
    string archiveId,
    WorkbenchRepository repository,
    CancellationToken cancellationToken) =>
{
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    return ingestion is null
        ? Results.NotFound()
        : Results.Ok(await repository.GetCandidatesAsync(archiveId, cancellationToken));
});

app.MapGet("/api/sources/{archiveId}/findings", async (
    string archiveId,
    WorkbenchRepository repository,
    CancellationToken cancellationToken) =>
{
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound();
    }

    var candidates = await repository.GetCandidatesAsync(archiveId, cancellationToken);
    return Results.Ok(candidates.Where(candidate => candidate.ReviewDecision == ReviewDecision.Accepted));
});

app.MapGet("/api/sources/{archiveId}/handoff", async (
    string archiveId,
    WorkbenchRepository repository,
    HandoffComposer composer,
    CancellationToken cancellationToken) =>
{
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound();
    }

    if (ingestion.SourceId is null || ingestion.Project is null || ingestion.SourceFormat is null || ingestion.Synthetic is null)
    {
        return Results.Conflict(new { error = "The source has not produced a valid session yet." });
    }

    var candidates = await repository.GetCandidatesAsync(archiveId, cancellationToken);
    var source = new HandoffSource(archiveId, ingestion.SourceId, ingestion.Project, ingestion.SourceFormat, ingestion.Synthetic.Value);
    return Results.Ok(composer.Compose(source, candidates));
});

app.MapGet("/api/sources/{archiveId}/evidence/{recordId}", async (
    string archiveId,
    string recordId,
    WorkbenchRepository repository,
    SourceParserDispatcher parser,
    CancellationToken cancellationToken) =>
{
    var archive = await repository.GetArchiveAsync(archiveId, cancellationToken);
    if (archive is null)
    {
        return Results.NotFound();
    }

    try
    {
        var source = parser.Parse(archive.FileName, archive.OriginalBytes);
        var record = source.Records.SingleOrDefault(item => item.Id == recordId);
        return record is null
            ? Results.NotFound()
            : Results.Ok(new
            {
                archiveId,
                source.SourceId,
                source.Project,
                source.Format,
                record.Id,
                record.Sequence,
                record.Actor,
                record.Kind,
                record.Text,
                record.References
            });
    }
    catch (SourceFormatException exception)
    {
        return Results.UnprocessableEntity(new { error = exception.Message });
    }
});

app.MapGet("/api/sources/{archiveId}/original", async (
    string archiveId,
    WorkbenchRepository repository,
    CancellationToken cancellationToken) =>
{
    var archive = await repository.GetArchiveAsync(archiveId, cancellationToken);
    if (archive is not null)
    {
        return Results.File(archive.OriginalBytes, archive.ContentType, archive.FileName, enableRangeProcessing: false);
    }

    var deletion = await repository.GetSourceDeletionAsync(archiveId, cancellationToken);
    return deletion is null
        ? Results.NotFound()
        : Results.Json(new
        {
            error = "The source was deleted. Its original bytes are no longer available.",
            deletion.DeletedAtUtc
        }, statusCode: StatusCodes.Status410Gone);
});

app.MapGet("/api/sources/{archiveId}/export", async (
    string archiveId,
    WorkbenchRepository repository,
    CancellationToken cancellationToken) =>
{
    SourceExportPackage? export;
    try
    {
        export = await repository.ExportSourceAsync(archiveId, cancellationToken);
    }
    catch (SourceCatalogueIncompleteException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
    catch (SourceExportNotTerminalException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }

    if (export is not null)
    {
        return Results.File(export.Bytes, "application/zip", export.FileName, enableRangeProcessing: false);
    }

    var deletion = await repository.GetSourceDeletionAsync(archiveId, cancellationToken);
    return deletion is null
        ? Results.NotFound()
        : Results.Json(new
        {
            error = "The source was deleted. Its original bytes and catalogue records are no longer available.",
            deletion.DeletedAtUtc
        }, statusCode: StatusCodes.Status410Gone);
});

app.MapDelete("/api/sources/{archiveId}", async (
    string archiveId,
    [Microsoft.AspNetCore.Mvc.FromBody] SourceDeletionRequest request,
    WorkbenchRepository repository,
    DaprClient daprClient,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.ConfirmSha256))
    {
        return Results.BadRequest(new { error = "confirmSha256 must contain the source's full SHA-256 hash." });
    }

    var confirmedSha256 = request.ConfirmSha256.Trim();
    var existingDeletion = await repository.GetSourceDeletionAsync(archiveId, cancellationToken);
    if (existingDeletion is not null)
    {
        var replay = await repository.DeleteSourceAsync(
            archiveId,
            confirmedSha256,
            existingDeletion.WorkflowInstanceId ?? $"ingest-v2-{archiveId}",
            existingDeletion.DeletedAtUtc,
            cancellationToken);
        if (replay.Outcome == SourceDeletionOutcome.HashMismatch)
        {
            return Results.BadRequest(new
            {
                error = "confirmSha256 does not match the source being deleted."
            });
        }

        return await PurgeDeletedSourceWorkflowAsync(
            daprClient,
            replay,
            alreadyDeleted: true,
            cancellationToken);
    }

    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        var archive = await repository.GetArchiveAsync(archiveId, cancellationToken);
        return archive is null
            ? Results.NotFound()
            : Results.Conflict(new
            {
                error = "The source catalogue is incomplete and cannot be deleted safely."
            });
    }

    WorkflowDeletionReadiness readiness;
    try
    {
        readiness = await daprClient.InvokeMethodAsync<WorkflowDeletionReadiness>(
            HttpMethod.Get,
            workerAppId,
            $"internal/workflows/{ingestion.WorkflowInstanceId}/deletion-readiness",
            cancellationToken);
    }
    catch (Exception exception)
    {
        return Results.Json(new
        {
            error = "Workflow deletion readiness could not be established; the source was not deleted.",
            detail = exception.Message
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    if (!readiness.Terminal)
    {
        return Results.Conflict(new
        {
            error = "The source workflow must complete before deletion.",
            workflowStatus = readiness.Status
        });
    }

    var result = await repository.DeleteSourceAsync(
        archiveId,
        confirmedSha256,
        ingestion.WorkflowInstanceId,
        DateTimeOffset.UtcNow,
        cancellationToken);
    if (result.Outcome is SourceDeletionOutcome.Deleted or SourceDeletionOutcome.AlreadyDeleted)
    {
        return await PurgeDeletedSourceWorkflowAsync(
            daprClient,
            result,
            result.Outcome == SourceDeletionOutcome.AlreadyDeleted,
            cancellationToken);
    }

    return result.Outcome switch
    {
        SourceDeletionOutcome.NotFound => Results.NotFound(),
        SourceDeletionOutcome.HashMismatch => Results.BadRequest(new
        {
            error = "confirmSha256 does not match the source being deleted."
        }),
        SourceDeletionOutcome.NotTerminal => Results.Conflict(new
        {
            error = "Only a reviewed or failed source can be deleted.",
            status = result.CurrentStatus?.ToString()
        }),
        SourceDeletionOutcome.WorkflowNotTerminal => Results.Conflict(new
        {
            error = "The source workflow changed while deletion was being prepared; retry after it is terminal."
        }),
        _ => Results.Conflict(new
        {
            error = "The source catalogue is incomplete and cannot be deleted safely."
        })
    };
});

app.MapPost("/api/candidates/review", async (
    ReviewRequest request,
    WorkbenchRepository repository,
    AcceptedWorkRepository acceptedWork,
    DaprClient daprClient,
    CancellationToken cancellationToken) =>
{
    if (request.Decision is not ReviewDecision.Accepted and not ReviewDecision.Rejected)
    {
        return Results.BadRequest(new { error = "A candidate must be explicitly accepted or rejected." });
    }

    if (string.IsNullOrWhiteSpace(request.Reviewer) || request.Reviewer.Length > 128)
    {
        return Results.BadRequest(new { error = "Reviewer must contain between 1 and 128 characters." });
    }

    if (string.IsNullOrWhiteSpace(request.CandidateId) || request.CandidateId.Length > 256)
    {
        return Results.BadRequest(new { error = "Candidate id is required." });
    }

    var candidate = await repository.GetCandidateAsync(request.CandidateId, cancellationToken);
    if (candidate is null)
    {
        return Results.NotFound(new { error = $"Candidate '{request.CandidateId}' does not exist." });
    }

    var ingestion = await repository.GetIngestionAsync(candidate.ArchiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.Conflict(new { error = "The candidate source has no ingestion workflow record." });
    }
    var isLegacyWorkflow = !ingestion.WorkflowInstanceId.StartsWith("ingest-v2-", StringComparison.Ordinal);

    try
    {
        await acceptedWork.AcceptReviewAsync(candidate.ArchiveId, candidate.Id, request.Decision, request.Reviewer, cancellationToken);
    }
    catch (AcceptedWorkConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (ReviewConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (SourcePreviouslyDeletedException) { return Results.StatusCode(StatusCodes.Status410Gone); }

    if (candidate.ReviewDecision != ReviewDecision.Pending)
    {
        if (candidate.ReviewDecision != request.Decision)
        {
            return Results.Conflict(new { error = $"Candidate '{candidate.Id}' already has review decision '{candidate.ReviewDecision}'." });
        }

        if (!isLegacyWorkflow)
        {
            return Results.Ok(new { candidate, workflowNotificationQueued = false, reviewPersisted = true });
        }
    }

    try
    {
        var notification = await daprClient.InvokeMethodAsync<ReviewNotificationRequest, ReviewNotificationResponse>(
            HttpMethod.Post,
            workerAppId,
            $"internal/imports/{candidate.ArchiveId}/review-notification",
            new ReviewNotificationRequest(candidate.Id, request.Decision, request.Reviewer.Trim()),
            cancellationToken);
        if (!notification.Accepted)
        {
            if (notification.AlreadyPersisted)
            {
                var persisted = await repository.GetCandidateAsync(candidate.Id, cancellationToken);
                return Results.Ok(new { candidate = persisted ?? candidate, workflowNotificationQueued = false, reviewPersisted = true });
            }

            return Results.Conflict(new { error = $"Candidate '{candidate.Id}' already has review decision '{notification.CurrentDecision}'." });
        }

        if (notification.ReviewPersisted)
        {
            var persisted = await repository.GetCandidateAsync(candidate.Id, cancellationToken);
            return Results.Ok(new { candidate = persisted ?? candidate, workflowNotificationQueued = true, reviewPersisted = true });
        }

        return Results.Accepted($"/api/sources/{candidate.ArchiveId}/status", new
        {
            archiveId = candidate.ArchiveId,
            candidateId = candidate.Id,
            decision = request.Decision.ToString(),
            workflowNotificationQueued = true,
            reviewPersisted = false
        });
    }
    catch (Exception exception)
    {
        return Results.Json(new
        {
            archiveId = candidate.ArchiveId,
            candidateId = candidate.Id,
            decision = request.Decision.ToString(),
            workflowNotificationQueued = (bool?)null,
            reviewPersisted = false,
            retry = "Queue status is unknown. Refresh the source before retrying the same decision.",
            notificationFailure = exception.Message
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.Run();

static async Task<object> TryGetWorkflowStatusAsync(
    DaprClient daprClient,
    string workflowInstanceId,
    CancellationToken cancellationToken)
{
    try
    {
        return await daprClient.InvokeMethodAsync<WorkflowStatusResponse>(
            HttpMethod.Get,
            workerAppId,
            $"internal/workflows/{workflowInstanceId}",
            cancellationToken);
    }
    catch (Exception exception)
    {
        return new { status = "Unavailable", detail = exception.Message };
    }
}

static async Task<IResult> PurgeDeletedSourceWorkflowAsync(
    DaprClient daprClient,
    SourceDeletionResult deletion,
    bool alreadyDeleted,
    CancellationToken cancellationToken)
{
    var tombstone = deletion.Tombstone
        ?? throw new InvalidOperationException("A successful source deletion must retain a tombstone.");
    var workflowInstanceId = tombstone.WorkflowInstanceId ?? $"ingest-v2-{tombstone.Id}";
    try
    {
        var purge = await daprClient.InvokeMethodAsync<WorkflowPurgeResponse>(
            HttpMethod.Delete,
            workerAppId,
            $"internal/workflows/{workflowInstanceId}/retained-state",
            cancellationToken);
        return Results.Ok(new
        {
            deleted = true,
            alreadyDeleted,
            workflowStateDeleted = purge.Purged || purge.AlreadyAbsent,
            tombstone
        });
    }
    catch (Exception exception)
    {
        return Results.Json(new
        {
            deleted = true,
            alreadyDeleted,
            workflowStateDeleted = false,
            retry = "Repeat the same DELETE request to finish purging terminal workflow state.",
            purgeFailure = exception.Message,
            tombstone
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

internal sealed record ScheduleWorkflowRequest(string ArchiveId);
internal sealed record ScheduleWorkflowResponse(string ArchiveId, string WorkflowInstanceId, bool WorkflowExists, string WorkflowStatus);
internal sealed record WorkflowStatusResponse(bool Exists, string Status, DateTimeOffset? CreatedAt, DateTimeOffset? LastUpdatedAt, string? Failure);
internal sealed record ReviewRequest(string CandidateId, ReviewDecision Decision, string Reviewer);
internal sealed record ReviewNotificationRequest(string CandidateId, ReviewDecision Decision, string Reviewer);
internal sealed record ReviewNotificationResponse(bool Accepted, bool AlreadyPersisted, bool ReviewPersisted, ReviewDecision? CurrentDecision);
internal sealed record MaintenanceRetryRequest(
    string AttemptId,
    int MaxItems = AgentMemorySubmissionCoordinator.DefaultMaintenanceBudget);
internal sealed record SourceDeletionRequest(string ConfirmSha256);
internal sealed record WorkflowDeletionReadiness(bool Exists, bool Terminal, string Status);
internal sealed record WorkflowPurgeResponse(bool Purged, bool AlreadyAbsent);

public partial class Program;
