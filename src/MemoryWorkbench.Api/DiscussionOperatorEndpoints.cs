using System.Text.Json.Serialization;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using static MemoryWorkbench.Api.DiscussionEndpoints;

namespace MemoryWorkbench.Api;

internal static class DiscussionOperatorEndpoints
{
    internal static void MapDiscussionOperator(this WebApplication app)
    {
        var group = app.MapGroup("/api/discussions/operator")
            .AddEndpointFilter(MemoryScopeManagementEndpoints.ValidateLocalOperatorAsync);
        group.MapPost("/inspect", InspectAsync);
        group.MapPost("/recall", RecallAsync);
        group.MapPost("/correct", CorrectAsync);
        group.MapPost("/retire", RetireAsync);
        group.MapPost("/forget", ForgetAsync);
    }

    private static async Task<IResult> InspectAsync(
        InspectRequest request, DiscussionRepository repository, CancellationToken cancellationToken)
    {
        if (!IsExactScope(request.Project) || !IsExactValue(request.ThreadId, 256))
            return InvalidThread();

        var inspection = await repository.InspectAsync(request.Project, request.ThreadId, cancellationToken);
        return inspection is null ? Results.NotFound() : Results.Ok(new
        {
            inspection.Project,
            inspection.ThreadId,
            inspection.IsRetired,
            currentRevision = DescribeRevision(inspection.CurrentRevision),
            historicalRevisions = inspection.HistoricalRevisions.Select(DescribeRevision)
        });
    }

    private static async Task<IResult> RecallAsync(
        RecallRequest request, DiscussionRepository repository, IOptions<JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        if (!IsExactScope(request.Project) || !IsText(request.Query, 500, allowMultiline: true)
            || request.Limit is not (>= 1 and <= 3))
        {
            return Results.BadRequest(new { error = "An exact scope in project, a query of 1 to 500 characters, and a limit of 1 to 3 are required." });
        }

        var items = await repository.RecallAsync(request.Project, request.Query, request.Limit.Value, cancellationToken);
        return CreateRecallResponse(repository, request.Project, items, jsonOptions.Value.SerializerOptions);
    }

    private static async Task<IResult> CorrectAsync(
        CorrectRequest request, DiscussionRepository repository, CancellationToken cancellationToken)
    {
        if (!IsExactScope(request.Project) || !IsExactValue(request.ThreadId, 256))
            return InvalidThread();
        if (request.ExpectedRevision is not > 0 || !IsExactValue(request.SubmissionId, 256)
            || !IsText(request.Summary, 1200, allowMultiline: true))
        {
            return Results.BadRequest(new { error = "A positive expected revision, a submission ID, and a summary of 1 to 1200 characters are required." });
        }

        try
        {
            var receipt = await repository.CorrectAsync(request.Project, request.ThreadId, request.ExpectedRevision.Value,
                request.SubmissionId, request.Summary, cancellationToken);
            return receipt is null ? Results.NotFound() : Results.Ok(receipt);
        }
        catch (DiscussionRevisionConflictException)
        {
            return Conflict();
        }
    }

    private static async Task<IResult> RetireAsync(
        RetireRequest request, DiscussionRepository repository, CancellationToken cancellationToken)
    {
        if (!IsExactScope(request.Project) || !IsExactValue(request.ThreadId, 256))
            return InvalidThread();
        if (request.ExpectedRevision is not > 0)
            return InvalidExpectedRevision();

        try
        {
            return await repository.RetireAsync(request.Project, request.ThreadId, request.ExpectedRevision.Value, cancellationToken)
                ? Results.NoContent() : Results.NotFound();
        }
        catch (DiscussionRevisionConflictException)
        {
            return Conflict();
        }
    }

    private static async Task<IResult> ForgetAsync(
        ForgetRequest request, DiscussionRepository repository, CancellationToken cancellationToken)
    {
        if (!IsExactScope(request.Project) || !IsExactValue(request.ThreadId, 256))
            return InvalidThread();
        if (request.ExpectedRevision is not > 0)
            return InvalidExpectedRevision();
        if (request.ExpectedRetired is null)
            return Results.BadRequest(new { error = "An expected retirement state is required." });
        if (!string.Equals(request.ConfirmThreadId, request.ThreadId, StringComparison.Ordinal))
            return Results.BadRequest(new { error = "confirmThreadId must exactly match the thread ID." });

        try
        {
            return await repository.ForgetAsync(request.Project, request.ThreadId, request.ExpectedRevision.Value,
                request.ExpectedRetired.Value, cancellationToken) ? Results.NoContent() : Results.NotFound();
        }
        catch (DiscussionRevisionConflictException)
        {
            return Conflict();
        }
    }

    private static object DescribeRevision(DiscussionRevision revision) => new
    {
        revision.ThreadId,
        revision.Revision,
        revision.Summary,
        revision.SourceId,
        revision.Locator,
        revision.UpdatedAtUtc,
        revision.SubmittedBy,
        revision.CorrectedByOperator
    };

    private static IResult InvalidThread() =>
        Results.BadRequest(new { error = "An exact scope in project and an exact thread ID of up to 256 characters are required." });

    private static IResult InvalidExpectedRevision() =>
        Results.BadRequest(new { error = "A positive expected revision is required." });

    private static IResult Conflict() =>
        Results.Conflict(new { error = "The thread state, expected revision, or submission ID conflicts with the stored discussion." });

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record InspectRequest(string? Project, string? ThreadId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RecallRequest(string? Project, string? Query,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? Limit);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record CorrectRequest(string? Project, string? ThreadId,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? ExpectedRevision,
        string? SubmissionId, string? Summary);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RetireRequest(string? Project, string? ThreadId,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? ExpectedRevision);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ForgetRequest(string? Project, string? ThreadId,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? ExpectedRevision, bool? ExpectedRetired, string? ConfirmThreadId);
}
