using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api;

internal static class MemoryInspectionEndpoints
{
    private static readonly HashSet<string> SearchParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "project", "scope", "scopeKind", "lifecycle", "kind", "verification", "q", "tag", "tags", "sort", "limit", "offset"
    };

    public static void MapMemoryInspection(this WebApplication app)
    {
        var inspection = app.MapGroup("/api/memory").AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        inspection.MapGet("/scopes", async (MemoryInspection reader, CancellationToken cancellationToken) =>
            Results.Ok(await reader.GetScopesAsync(cancellationToken)));

        inspection.MapGet("/stats", async (HttpRequest request, MemoryInspection reader, CancellationToken cancellationToken) =>
        {
            if (request.Query.Any(parameter =>
                !parameter.Key.Equals("days", StringComparison.OrdinalIgnoreCase) || parameter.Value.Count != 1))
                return Results.BadRequest(new { error = "Supply only the optional days parameter, once." });

            if (!TryReadBound(request.Query, "days", 30, 7, 90, out var days, out var error))
                return Results.BadRequest(new { error });

            return Results.Ok(await reader.GetStatisticsAsync(days, cancellationToken));
        });

        inspection.MapGet("/search", async (HttpRequest request, MemoryInspection reader,
            IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, CancellationToken cancellationToken) =>
        {
            if (!TryParseSearch(request.Query, out var filter, out var error))
                return Results.BadRequest(new { error });

            var page = await reader.SearchAsync(filter!, cancellationToken);
            var statistics = await reader.GetMemoryStatisticsAsync(page.Items.Select(memory => memory.Id), cancellationToken);
            return Results.Ok(new
            {
                Items = page.Items.Select(memory => WithStatistics(memory, statistics.GetValueOrDefault(memory.Id),
                    json.Value.SerializerOptions)).ToArray(),
                page.TotalCount,
                page.Limit,
                page.Offset
            });
        });
    }

    internal static JsonObject WithStatistics(
        AgentMemoryRecord memory, RetrievalStatistics? statistics, JsonSerializerOptions options)
    {
        var item = JsonSerializer.SerializeToNode(memory, options)!.AsObject();
        item["revision"] = OwnerFactIndex.Revision(memory);
        item["retrievalCount"] = statistics?.RetrievalCount ?? 0;
        item["lastRetrievedAtUtc"] = statistics?.LastRetrievedAtUtc;
        return item;
    }

    private static bool TryParseSearch(IQueryCollection query, out MemoryInspectionQuery? filter, out string? error)
    {
        filter = null;
        error = null;
        foreach (var (key, values) in query)
        {
            if (!SearchParameters.Contains(key) || (values.Count != 1 && !ContextLookup.IsTagParameter(key)))
            {
                error = "Supply only recognized search parameters, once each.";
                return false;
            }
        }

        var project = Read(query, "project");
        var scope = Read(query, "scope");
        if (project is not null && scope is not null)
        {
            error = "Supply at most one exact 'project' or 'scope' query parameter.";
            return false;
        }

        MemoryScope? parsed = null;
        if ((project ?? scope) is { } exactScope && !MemoryScope.TryParse(exactScope, out parsed, out error))
            return false;

        if (!MemoryScope.TryParseOptionalKind(Read(query, "scopeKind"), out var scopeKind, out error))
            return false;

        if (!TryReadEnum<MemoryLifecycle>(query, "lifecycle", out var lifecycle, out error)
            || !TryReadEnum<AgentMemoryKind>(query, "kind", out var kind, out error)
            || !TryReadEnum<MemoryVerification>(query, "verification", out var verification, out error))
            return false;

        var search = Read(query, "q");
        if (search?.Length > MemoryInspectionQuery.MaximumSearchLength || search?.Contains('\0') == true)
        {
            error = $"q must be at most {MemoryInspectionQuery.MaximumSearchLength} characters and cannot contain NUL.";
            return false;
        }

        if (parsed?.Key.Contains('\0') == true)
        {
            error = "An exact scope cannot contain NUL.";
            return false;
        }

        var sort = Read(query, "sort");
        if (sort is not (null or "newest" or "oldest"))
        {
            error = "sort must be 'newest' or 'oldest'.";
            return false;
        }

        if (!TryReadBound(query, "limit", MemoryInspectionQuery.DefaultLimit, 1, MemoryInspectionQuery.MaximumLimit, out var limit, out error)
            || !TryReadBound(query, "offset", 0, 0, MemoryInspectionQuery.MaximumOffset, out var offset, out error))
            return false;

        var rawTags = ContextLookup.ReadTags(query);
        string[] tags;
        try
        {
            tags = MemoryTags.Normalize(rawTags, requireTag: rawTags is not null);
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }

        filter = new MemoryInspectionQuery(parsed?.Key, scopeKind, lifecycle, kind, verification,
            string.IsNullOrWhiteSpace(search) ? null : search.Trim(), sort == "oldest", limit, offset)
        {
            Tags = tags
        };
        return true;
    }

    private static string? Read(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var values) ? values[0] : null;

    private static bool TryReadEnum<T>(IQueryCollection query, string name, out T? value, out string? error)
        where T : struct, Enum
    {
        value = null;
        error = null;
        if (Read(query, name) is not { } raw)
            return true;

        if (Enum.TryParse<T>(raw, ignoreCase: true, out var parsed)
            && string.Equals(Enum.GetName(parsed), raw, StringComparison.OrdinalIgnoreCase))
        {
            value = parsed;
            return true;
        }

        error = $"{name} must be one of {string.Join(", ", Enum.GetNames<T>())}.";
        return false;
    }

    private static bool TryReadBound(
        IQueryCollection query, string name, int fallback, int minimum, int maximum, out int value, out string? error)
    {
        value = fallback;
        error = null;
        if (Read(query, name) is not { } raw)
            return true;

        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= minimum && value <= maximum)
            return true;

        error = $"{name} must be an integer from {minimum} to {maximum}.";
        return false;
    }
}
