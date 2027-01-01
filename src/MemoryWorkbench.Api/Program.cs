using MemoryWorkbench.Telemetry;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryWorkbench.Api.Jobs;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using System.Net;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using ModelContextProtocol.AspNetCore;

const long maximumSourceBytes = 16 * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);
builder.AddWorkbenchMetrics();
var companionAccess = new CompanionAccess(builder.Configuration);
builder.AddNpgsqlDataSource("workbench");
builder.Services.AddWorkbenchPersistence();
var discussionEmbedding = builder.Configuration.GetSection("DiscussionRecall:Embedding");
if (companionAccess.Restricted
    && discussionEmbedding["PythonExecutable"] is { } python && Path.IsPathFullyQualified(python)
    && discussionEmbedding["ModelDirectory"] is { } model && Path.IsPathFullyQualified(model))
{
    builder.Services.AddSingleton<ILocalEmbeddingProvider>(_ => new LocalEmbeddingProvider(python, model));
}
builder.Services.AddSingleton<SourceParserDispatcher>();
builder.Services.AddSingleton<HandoffComposer>();
builder.Services.AddSingleton<ProjectContextComposer>();
builder.Services.AddScoped<AgentMemorySubmissionCoordinator>();
builder.Services.AddScoped<ProjectContextReader>();
builder.Services.AddSingleton<RetrievalStatisticsWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<RetrievalStatisticsWorker>());
builder.Services.AddSingleton(companionAccess);
var hierarchy = new ScopeHierarchy(builder.Configuration);
builder.Services.AddHttpContextAccessor();
var mcp = builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless);
if (companionAccess.Restricted)
    mcp.WithTools<CompanionContextTools>();
else
    mcp.WithTools<ProjectContextTools>();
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
builder.Services.AddSingleton<FixtureCandidateExtractor>();
builder.Services.AddSingleton<MemoryMaintenancePlanner>();
builder.Services.AddSingleton<IVerificationEvidenceReader, AuthorizedSyntheticVerificationEvidenceReader>();
builder.Services.AddSingleton<ProviderSettings>();
builder.Services.AddScoped<MemoryMaintenanceExecutor>();
builder.Services.AddScoped<DurableJobProcessor>();
builder.Services.AddScoped<IAcceptedWorkWorkflowGateway, PostgresAcceptedWorkGateway>();
builder.Services.AddScoped<AcceptedWorkRecovery>();
builder.Services.AddSingleton<DurableJobWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<DurableJobWorker>());
builder.Services.AddHealthChecks().AddCheck<DurableJobWorker>("backgroundWorker");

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
else
{
    app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/operator/memory/correction"), branch =>
        branch.UseExceptionHandler(errors => errors.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.Headers.CacheControl = "no-store";
            return context.Response.WriteAsJsonAsync(new { error = "Correction failed." });
        })));
}
app.Use(companionAccess.InvokeAsync);
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAntiforgery();
app.MapGet("/api/antiforgery", (Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, HttpContext context) =>
    Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
// Historical only. The worker health check continues to determine current readiness.
var recallWarmupAtStartup = "skipped";
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = (context, report) =>
    {
        var status = report.Status == HealthStatus.Healthy ? "ready" : "unavailable";
        var backgroundWorker = report.Entries["backgroundWorker"].Status.ToString();
        return companionAccess.Restricted
            ? context.Response.WriteAsJsonAsync(new { status, backgroundWorker, recallWarmupAtStartup })
            : context.Response.WriteAsJsonAsync(new { status, backgroundWorker });
    }
});
app.MapMcp("/mcp");
app.MapMemoryInspection();
app.MapMemoryScopeManagement();
if (companionAccess.Restricted)
{
    app.MapDiscussions();
}
else
{
    app.MapDiscussionOperator();
    app.MapOwnerCorrection();
}

app.MapGet("/api/dashboard", async (
    HttpContext context, WorkbenchRepository repository, ProviderSettings settings, CancellationToken cancellationToken) =>
{
    var sources = await repository.GetIngestionsAsync(cancellationToken);
    var pickerOpen = context.Request.Headers["X-Provider-Picker"] == "open";
    var (semanticCurator, tagGeneration) = await settings.DescribeCuratorsAsync(cancellationToken, pickerOpen);
    return Results.Ok(new
    {
        sources = sources.Select(DescribeIngestion),
        semanticCurator,
        tagGeneration,
        verifier = await settings.DescribeAsync("verifier", cancellationToken, pickerOpen)
    });
});

app.MapPut("/api/operator/providers/{role}", async (
    string role, HttpContext context, ProviderSettings settings, CancellationToken cancellationToken) =>
{
    if (role is not ("curator" or "tags" or "verifier"))
        return Results.NotFound();
    if (!context.Request.HasJsonContentType())
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    try
    {
        var request = await context.Request.ReadFromJsonAsync<ProviderRequest>(cancellationToken);
        if (request is not null && await settings.SaveAsync(role, request, cancellationToken))
            return Results.Ok(new { saved = true });
    }
    catch (JsonException)
    {
        // Never echo raw input or deserialization details.
    }
    return Results.BadRequest(new { error = "Choose allowed providers and models for this role." });
}).AddEndpointFilter(MemoryScopeManagementEndpoints.ValidateLocalOperatorAsync);

app.MapPost("/internal/recovery/accepted-work", async (
    AcceptedWorkRecoveryCommand command, HttpContext context, AcceptedWorkRecovery recovery, CancellationToken cancellationToken) =>
{
    var address = context.Connection.RemoteIpAddress;
    if (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    try { return Results.Ok(await recovery.RecoverAsync(command, cancellationToken)); }
    catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
});

app.MapGet("/api/context", async (
    HttpContext httpContext,
    ProjectContextReader reader,
    CancellationToken cancellationToken) =>
{
    if (!ContextLookup.TryParseHttp(httpContext.Request.Query, out var rawScope, out var query, out var limit,
        out var includeAncestors, out var queryError))
    {
        return Results.BadRequest(new { error = queryError });
    }

    var result = await reader.ReadHttpAsync(rawScope, CompanionAccess.Grant(httpContext), cancellationToken,
        query, limit, ContextLookup.ReadTags(httpContext.Request.Query), includeAncestors ? hierarchy : null);
    if (result.Context is not null)
        reader.RecordSuccess(result, RetrievalChannel.Rest);
    return result.StatusCode switch
    {
        StatusCodes.Status200OK => Results.Bytes(result.Json!, "application/json"),
        StatusCodes.Status400BadRequest => Results.BadRequest(new { error = result.Error ?? "An exact project or owner/personal scope is required." }),
        _ => Results.StatusCode(result.StatusCode)
    };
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
            if (!await CompanionAccess.AllowsMemoryAsync(grant, outcome.Memory.Project, outcome.Memory, repository, cancellationToken))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
        }
        return Results.Accepted($"/api/memory/{outcome.Memory.Id}", outcome);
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
    HttpContext httpContext,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    if (!TryResolveScopeQuery(httpContext.Request, out var rawScope, out var queryError)
        || !MemoryScope.TryParse(rawScope, out var scope, out queryError))
    {
        return Results.BadRequest(new { error = queryError });
    }

    return Results.Ok(await repository.GetForProjectAsync(scope!.Key, cancellationToken));
});

app.MapGet("/api/memory/{memoryId}", async (
    string memoryId,
    AgentMemoryRepository repository,
    MemoryInspection inspection,
    Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json,
    CancellationToken cancellationToken) =>
{
    var memory = await repository.GetAsync(memoryId, cancellationToken);
    if (memory is null)
        return Results.NotFound();

    var statistics = await inspection.GetMemoryStatisticsAsync([memoryId], cancellationToken);
    return Results.Ok(MemoryInspectionEndpoints.WithStatistics(memory, statistics.GetValueOrDefault(memoryId),
        json.Value.SerializerOptions));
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
    HttpContext httpContext,
    AgentMemoryRepository repository,
    CancellationToken cancellationToken) =>
{
    if (!TryResolveScopeQuery(httpContext.Request, out var rawScope, out var queryError)
        || !MemoryScope.TryParse(rawScope, out var scope, out queryError))
    {
        return Results.BadRequest(new { error = queryError });
    }

    return Results.Ok(await repository.GetMaintenanceRunsAsync(scope!.Key, cancellationToken));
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
        return Results.Accepted($"/api/memory/{memory.Id}", outcome);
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

    return Results.Accepted($"/api/sources/{hash}/status", new
    {
        archiveId = hash,
        duplicate = !stored.Created,
        originalBytesPreserved = true,
        workflowInstanceId = stored.Ingestion.WorkflowInstanceId,
        workflowStatus = stored.Ingestion.Status.ToString()
    });
});

app.MapGet("/api/sources/{archiveId}/status", async (
    string archiveId,
    WorkbenchRepository repository,
    CancellationToken cancellationToken) =>
{
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    if (ingestion is null)
    {
        return Results.NotFound();
    }

    return Results.Ok(DescribeIngestion(ingestion));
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
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.ConfirmSha256))
    {
        return Results.BadRequest(new { error = "confirmSha256 must contain the source's full SHA-256 hash." });
    }

    var confirmedSha256 = request.ConfirmSha256.Trim();
    var ingestion = await repository.GetIngestionAsync(archiveId, cancellationToken);
    var result = await repository.DeleteSourceAsync(
        archiveId,
        confirmedSha256,
        ingestion?.WorkflowInstanceId ?? string.Empty,
        DateTimeOffset.UtcNow,
        cancellationToken);

    return result.Outcome switch
    {
        SourceDeletionOutcome.Deleted or SourceDeletionOutcome.AlreadyDeleted => Results.Ok(new
        {
            deleted = true,
            alreadyDeleted = result.Outcome == SourceDeletionOutcome.AlreadyDeleted,
            tombstone = result.Tombstone
        }),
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
            error = "The source ingestion changed while deletion was being prepared. Retry the request."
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

    try
    {
        var receipt = await acceptedWork.AcceptReviewAsync(
            candidate.ArchiveId, candidate.Id, request.Decision, request.Reviewer, cancellationToken);
        if (receipt.State == AcceptedWorkState.Applied)
        {
            var persisted = await repository.GetCandidateAsync(candidate.Id, cancellationToken);
            return Results.Ok(new { candidate = persisted ?? candidate, workflowNotificationQueued = false, reviewPersisted = true });
        }

        if (receipt.State != AcceptedWorkState.Pending)
            return Results.Conflict(new { error = "The accepted review has conflicting durable effects." });

        return Results.Accepted($"/api/sources/{candidate.ArchiveId}/status", new
        {
            archiveId = candidate.ArchiveId,
            candidateId = candidate.Id,
            decision = request.Decision.ToString(),
            workflowNotificationQueued = true,
            reviewPersisted = false
        });
    }
    catch (AcceptedWorkConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (ReviewConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (CandidateNotFoundException) { return Results.NotFound(); }
    catch (SourceCatalogueIncompleteException exception) { return Results.Conflict(new { error = exception.Message }); }
    catch (SourcePreviouslyDeletedException) { return Results.StatusCode(StatusCodes.Status410Gone); }
});

if (companionAccess.Restricted && app.Configuration.GetValue("DiscussionRecall:WarmAtStartup", true))
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DiscussionRepository>().WarmRecallAsync(timeout.Token);
        recallWarmupAtStartup = "succeeded";
    }
    catch (Exception ex) when (ex is not OutOfMemoryException)
    {
        // Optional optimization. Marten can wrap storage failures and cancellation.
        // Never log exception details, which may contain database or discussion data.
        recallWarmupAtStartup = "failed";
        app.Logger.LogWarning("Discussion recall initialization failed.");
    }
}

app.Run();

static bool TryResolveScopeQuery(HttpRequest request, out string? rawScope, out string? error)
{
    var projectValues = request.Query["project"];
    var scopeValues = request.Query["scope"];
    if (request.Query.Count != 1 || projectValues.Count + scopeValues.Count != 1)
    {
        rawScope = null;
        error = "Supply exactly one 'project' or 'scope' query parameter.";
        return false;
    }

    rawScope = projectValues.Count == 1 ? projectValues[0] : scopeValues[0];
    error = null;
    return true;
}

// Keep the workflow-shaped fields for the existing UI and API clients.
static object DescribeIngestion(IngestionRecord ingestion) => new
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
    workflow = new
    {
        exists = true,
        status = ingestion.Status.ToString(),
        createdAt = ingestion.CreatedAtUtc,
        lastUpdatedAt = ingestion.UpdatedAtUtc,
        failure = ingestion.Failure
    }
};

internal sealed record ReviewRequest(string CandidateId, ReviewDecision Decision, string Reviewer);
internal sealed record MaintenanceRetryRequest(
    string AttemptId,
    int MaxItems = AgentMemorySubmissionCoordinator.DefaultMaintenanceBudget);
internal sealed record SourceDeletionRequest(string ConfirmSha256);

public partial class Program;
