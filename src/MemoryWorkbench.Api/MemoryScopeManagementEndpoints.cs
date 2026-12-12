using System.Net;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Antiforgery;

namespace MemoryWorkbench.Api;

internal static class MemoryScopeManagementEndpoints
{
    public static void MapMemoryScopeManagement(this WebApplication app)
    {
        app.MapPost("/api/memory/tag-backfill", async (
            ScopeMaintenanceRequest request,
            DurableJobQueue queue,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var runId = await queue.EnqueueTagBackfillAsync(request.Scope, request.MaxItems, cancellationToken);
                return Results.Accepted($"/api/memory-maintenance/runs?scope={Uri.EscapeDataString(request.Scope)}", new { runId });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).AddEndpointFilter(ValidateLocalOperatorAsync);

        app.MapPost("/api/memory/verify", async (
            ScopeMaintenanceRequest request,
            DurableJobQueue queue,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var runId = await queue.EnqueueVerifyScopeAsync(request.Scope, request.MaxItems, cancellationToken);
                return Results.Accepted($"/api/memory-maintenance/runs?scope={Uri.EscapeDataString(request.Scope)}", new { runId });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).AddEndpointFilter(ValidateLocalOperatorAsync);

        app.MapPost("/api/memory/tags/merge", async (
            TagMergeRequest request,
            AgentMemoryRepository repository,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var merge = new MemoryTagMerge(request.Scope, request.SourceTag, request.TargetTag, request.Reason);
                var updatedCount = await repository.MergeTagsAsync(merge, DateTimeOffset.UtcNow, cancellationToken);
                return Results.Ok(new { updatedCount });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).AddEndpointFilter(ValidateLocalOperatorAsync);

        var group = app.MapGroup("/api/memory/{memoryId}").AddEndpointFilter(ValidateLocalOperatorAsync);
        group.MapPost("/move", (string memoryId, MoveRequest request, AgentMemoryRepository repository,
            CancellationToken cancellationToken) => ApplyAsync(
                memoryId, () => MemoryScopeChange.Move(request.SourceScope, MemoryScope.ParseOptionalKind(request.SourceScopeKind),
                    request.TargetScope, MemoryScope.ParseOptionalKind(request.TargetScopeKind), request.Reason), repository, cancellationToken));
        group.MapPost("/retire", (string memoryId, RetireRequest request, AgentMemoryRepository repository,
            CancellationToken cancellationToken) => ApplyAsync(
                memoryId, () => MemoryScopeChange.Retire(request.SourceScope,
                    MemoryScope.ParseOptionalKind(request.SourceScopeKind), request.Reason),
                repository, cancellationToken));
    }

    internal static async ValueTask<object?> ValidateLocalOperatorAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var host = context.Request.Host.Host.Trim('[', ']').TrimEnd('.');
        var allowedHosts = context.RequestServices.GetRequiredService<IConfiguration>()["AllowedHosts"];
        var localHost = IsAllowedOperatorHost(host, allowedHosts);
        if (context.RequestServices.GetRequiredService<CompanionAccess>().Restricted
            || !localHost || !IsLoopback(context.Connection.RemoteIpAddress))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        // The existing UI token route issues a cookie and request token. JSON endpoints
        // validate explicitly because token validation is automatic only for form-bound endpoints.
        var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
        if (!await antiforgery.IsRequestValidAsync(context))
            return Results.BadRequest(new { error = "A valid antiforgery token is required." });

        return await next(invocation);
    }

    private static bool IsLoopback(IPAddress? address) => address is not null
        && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    internal static bool IsAllowedOperatorHost(string rawHost, string? allowedHosts)
    {
        var host = rawHost.Trim().Trim('[', ']').TrimEnd('.');
        if (string.IsNullOrEmpty(host))
            return false;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) && host.Length > ".localhost".Length)
            || (IPAddress.TryParse(host, out var hostAddress) && IsLoopback(hostAddress)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(allowedHosts))
            return false;

        foreach (var rawEntry in allowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = rawEntry.Trim('[', ']').TrimEnd('.');
            if (string.IsNullOrEmpty(entry) || entry == "*")
                continue;

            if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = entry[1..]; // includes leading '.'
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length)
                    return true;
            }
            else if (host.Equals(entry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<IResult> ApplyAsync(
        string memoryId, Func<MemoryScopeChange> parse, AgentMemoryRepository repository,
        CancellationToken cancellationToken)
    {
        try
        {
            var audit = await repository.ChangeScopeAsync(memoryId, parse(), DateTimeOffset.UtcNow, cancellationToken);
            return Results.Ok(audit);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (MemoryNotFoundException exception)
        {
            return Results.NotFound(new { error = exception.Message });
        }
        catch (MemoryScopeConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (MemoryScopeChangeConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }

    private sealed record ScopeMaintenanceRequest(string Scope, int MaxItems = AgentMemorySubmissionCoordinator.DefaultMaintenanceBudget);

    private sealed record TagMergeRequest(string? Scope, string? SourceTag, string? TargetTag, string? Reason);

    private sealed record MoveRequest(
        string? SourceScope, string? SourceScopeKind,
        string? TargetScope, string? TargetScopeKind, string? Reason);

    private sealed record RetireRequest(string? SourceScope, string? SourceScopeKind, string? Reason);
}
