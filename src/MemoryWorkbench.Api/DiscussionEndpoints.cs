using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace MemoryWorkbench.Api;

internal static class DiscussionEndpoints
{
    internal const string RecallPath = "/api/discussions/recall";
    internal const string RevisionsPath = "/api/discussions/revisions";
    private const int MaximumRecallResponseBytes = 32 * 1024;

    internal static void MapDiscussions(this WebApplication app)
    {
        app.MapPost(RecallPath, RecallAsync);
        app.MapPost(RevisionsPath, SubmitAsync);
    }

    private static IResult RecallAsync(
        RecallRequest request,
        HttpContext context,
        DiscussionRepository repository,
        IOptions<JsonOptions> jsonOptions)
    {
        if (!IsExactScope(request.Project) || !IsText(request.Query, 500, allowMultiline: true)
            || request.Limit is not (>= 1 and <= 3))
        {
            return Results.BadRequest(new { error = "An exact scope in project, a query of 1 to 500 characters, and a limit of 1 to 3 are required." });
        }

        var grant = CompanionAccess.Grant(context);
        if (grant is null || !grant.AllowsScope(request.Project))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return new RecallResponse(repository, request.Project, request.Query, request.Limit.Value,
            grant.SourceIds, jsonOptions.Value.SerializerOptions);
    }

    internal sealed class RecallResponse(DiscussionRepository repository, string project, string query, int limit,
        string[]? sourceIds, JsonSerializerOptions options) : IResult
    {
        private static readonly TimeSpan ResponseWriteTimeout = TimeSpan.FromSeconds(5);

        public async Task ExecuteAsync(HttpContext context)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(235));
            try
            {
                var items = sourceIds is null
                    ? await repository.RecallAsync(project, query, limit, deadline.Token)
                    : await repository.RecallAsync(project, query, limit, sourceIds, deadline.Token);
                await repository.WithCurrentRecallAsync(project, items, WriteAsync, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
            {
                await WriteAsync([], context.RequestAborted);
            }

            async Task WriteAsync(IReadOnlyList<DiscussionRecallItem> current, CancellationToken selectionToken)
            {
                // A matching item that cannot fit is a size error, not an empty match set.
                var minimumCount = Math.Min(current.Count, 1);
                for (var count = current.Count; count >= minimumCount; count--)
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(
                        new { project, items = current.Take(count) }, options);
                    if (bytes.Length > MaximumRecallResponseBytes)
                        continue;

                    using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    writeDeadline.CancelAfter(ResponseWriteTimeout);
                    var response = context.Response;
                    selectionToken.ThrowIfCancellationRequested();
                    response.ContentType = "application/json";
                    response.ContentLength = bytes.Length;
                    try
                    {
                        await response.Body.WriteAsync(bytes, writeDeadline.Token);
                        await response.Body.FlushAsync(writeDeadline.Token);
                    }
                    catch (OperationCanceledException) when (writeDeadline.IsCancellationRequested)
                    {
                        context.Abort();
                    }
                    return;
                }

                selectionToken.ThrowIfCancellationRequested();
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            }
        }
    }

    private static async Task<IResult> SubmitAsync(
        RevisionRequest request,
        HttpContext context,
        DiscussionRepository repository,
        CancellationToken cancellationToken)
    {
        if (!IsExactScope(request.Project) || !IsExactValue(request.ThreadId, 256)
            || !IsExactValue(request.SubmissionId) || request.ExpectedRevision is not >= 0
            || !IsText(request.Summary, 1200, allowMultiline: true) || !IsExactValue(request.SourceId, 512)
            || !IsExactValue(request.Locator, 512) || !IsExactValue(request.SubmittedBy))
        {
            return Results.BadRequest(new
            {
                error = "Supply an exact scope in project, a thread ID of up to 256 characters, a submission ID, a non-negative revision, a summary of 1 to 1200 characters, a source ID and locator of up to 512 characters each, and a caller."
            });
        }

        var grant = CompanionAccess.Grant(context);
        if (grant is null || !grant.AllowsScope(request.Project)
            || !string.Equals(request.SubmittedBy, grant.Caller, StringComparison.Ordinal)
            || !grant.SourceIds.Contains(request.SourceId, StringComparer.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var submission = new DiscussionRevisionSubmission(request.Project, request.ThreadId,
            request.ExpectedRevision.Value, request.SubmissionId, request.Summary,
            request.SourceId, request.Locator, request.SubmittedBy);
        try
        {
            return Results.Ok(await repository.SubmitAsync(submission, grant.SourceIds, cancellationToken));
        }
        catch (DiscussionRevisionConflictException)
        {
            return Results.Conflict(new { error = "The expected revision or submission ID conflicts with a stored revision." });
        }
        catch (DiscussionRevisionAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    internal static bool IsExactScope([NotNullWhen(true)] string? project) =>
        IsExactValue(project, MemoryScope.MaximumScopeLength) && MemoryScope.TryParse(project, out _, out _);

    internal static bool IsExactValue([NotNullWhen(true)] string? value, int maximumLength = int.MaxValue) =>
        IsText(value, maximumLength) && string.Equals(value, value.Trim(), StringComparison.Ordinal);

    internal static bool IsText([NotNullWhen(true)] string? value, int maximumLength, bool allowMultiline = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength)
        {
            return false;
        }

        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
            {
                return false;
            }

            remaining = remaining[consumed..];
            if (allowMultiline && rune.Value is '\r' or '\n' or '\t')
            {
                continue;
            }

            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                return false;
            }
        }

        return true;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RecallRequest(string? Project, string? Query,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? Limit);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RevisionRequest(string? Project, string? ThreadId,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] int? ExpectedRevision,
        string? SubmissionId, string? Summary, string? SourceId, string? Locator, string? SubmittedBy);
}
