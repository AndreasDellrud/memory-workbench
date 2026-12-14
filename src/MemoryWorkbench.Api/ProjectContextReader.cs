using System.Diagnostics;
using System.Text.Json;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.Options;

namespace MemoryWorkbench.Api;

public sealed record ProjectContextReadResult(
    int StatusCode,
    ProjectKnowledgeContext? Context = null,
    byte[]? Json = null,
    string? Error = null)
{
    internal int RecordCount { get; init; }
    internal IReadOnlyList<ProjectContextReadResult> Inherited { get; init; } = [];
    internal long StartedAt { get; init; }
    internal bool Filtered { get; init; }
    internal RetrievalAbstention Abstention { get; init; }
}

/// <summary>Shared retrieval boundary for REST and MCP; a denied read never becomes abstention.</summary>
public sealed class ProjectContextReader(
    WorkbenchRepository repository,
    AgentMemoryRepository memoryRepository,
    ProjectContextComposer composer,
    RetrievalStatisticsWorker statistics,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions)
{
    internal void RecordSuccess(ProjectContextReadResult result, RetrievalChannel channel)
    {
        statistics.Enqueue(result.Context!, channel, new RetrievalMeasurement(
            Stopwatch.GetElapsedTime(result.StartedAt), result.Filtered, result.Context!.Truncated, result.Abstention));
        foreach (var ancestor in result.Inherited)
            RecordSuccess(ancestor, channel);
    }

    internal async Task<ProjectContextReadResult> ReadHttpAsync(
        string? project, CompanionGrant? grant, CancellationToken cancellationToken,
        string? query, int? limit, string[]? tags, ScopeHierarchy? hierarchy)
    {
        if (hierarchy is null)
            return await ReadAsync(project, null, grant, cancellationToken, query, limit, tags);

        var local = await ReadExactAsync(project, null, grant, cancellationToken, query, limit, tags, limit, expanded: true);
        if (local.Context is null)
            return local;

        var inherited = new List<ProjectContextReadResult>();
        var count = local.RecordCount;
        var remaining = limit - local.Context.TotalAvailableCount;
        foreach (var parent in hierarchy.Ancestors(local.Context.Project))
        {
            CompanionGrant? permission = null;
            if (grant is not null)
            {
                if (!grant.InheritedProjects.TryGetValue(parent, out var sources))
                    break;
                // This permission exists only for this exact read. Never widen the request grant.
                permission = new CompanionGrant(grant.Caller, parent, sources, grant.TokenDigest);
            }

            var result = await ReadExactAsync(parent, null, permission, cancellationToken, query, limit, tags,
                remaining is < 0 ? 0 : remaining, expanded: true);
            if (result.StatusCode == StatusCodes.Status403Forbidden)
                break;
            if (result.Context is null)
                return result;

            count += result.RecordCount;
            if (grant is not null && count > CompanionAccess.MaximumContextRecords)
                return new(StatusCodes.Status413PayloadTooLarge);
            inherited.Add(result);
            remaining -= result.Context.TotalAvailableCount;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Local = local.Context,
            Inherited = inherited.Select(read => read.Context)
        }, jsonOptions.Value.SerializerOptions);
        if (grant is not null && bytes.Length > CompanionAccess.MaximumContextBytes)
            return new(StatusCodes.Status413PayloadTooLarge);
        return local with { Json = bytes, Inherited = inherited };
    }

    public Task<ProjectContextReadResult> ReadAsync(
        string? project,
        CompanionGrant? grant,
        CancellationToken cancellationToken) =>
        ReadAsync(project, null, grant, cancellationToken);

    public Task<ProjectContextReadResult> ReadAsync(
        string? project,
        string? scopeKind,
        CompanionGrant? grant,
        CancellationToken cancellationToken,
        string? query = null,
        int? limit = null,
        string[]? tags = null) =>
        ReadExactAsync(project, scopeKind, grant, cancellationToken, query, limit, tags, limit, expanded: false);

    private async Task<ProjectContextReadResult> ReadExactAsync(
        string? project, string? scopeKind, CompanionGrant? grant, CancellationToken cancellationToken,
        string? query, int? limit, string[]? tags, int? remaining, bool expanded)
    {
        var startedAt = Stopwatch.GetTimestamp();
        if (!MemoryScope.TryParseOptionalKind(scopeKind, out var expectedKind, out var kindError))
            return new(StatusCodes.Status400BadRequest, Error: kindError);
        if (!MemoryScope.TryParse(project, expectedKind, out var scope, out var scopeError))
            return new(StatusCodes.Status400BadRequest, Error: scopeError);
        if (grant is not null && !grant.AllowsScope(project!))
            return new(StatusCodes.Status403Forbidden);

        string[] normalizedTags;
        try
        {
            normalizedTags = ContextLookup.Validate(query, limit, tags);
        }
        catch (ArgumentException exception)
        {
            return new(StatusCodes.Status400BadRequest, Error: exception.Message);
        }

        var filtered = query is not null || normalizedTags.Length > 0;
        // A scope over the cap cannot be fully authorized. Expanded reads treat it as denied
        // so the cap cannot reveal the size of an otherwise inaccessible scope.
        var overflow = expanded ? StatusCodes.Status403Forbidden : StatusCodes.Status413PayloadTooLarge;
        int recordCount;
        bool? scopeExists = null;
        IReadOnlyList<KnowledgeCandidate> candidates = [];
        IReadOnlyList<AgentMemoryRecord> memories;
        if (grant is null && filtered)
        {
            memories = await memoryRepository.SearchForProjectAsync(scope!.Key, query?.Trim(), normalizedTags, cancellationToken);
            recordCount = memories.Count;
        }
        else if (grant is not null && filtered)
        {
            var snapshot = await memoryRepository.GetRankedSnapshotAsync(scope!.Key, query?.Trim(), normalizedTags,
                CompanionAccess.MaximumContextRecords, cancellationToken);
            recordCount = snapshot.Candidates.Count + snapshot.Memories.Count;
            if (recordCount > CompanionAccess.MaximumContextRecords)
                return new(overflow);
            if (!CompanionAccess.AllowsContext(grant, scope.Key, snapshot.Candidates, snapshot.Memories))
                return new(StatusCodes.Status403Forbidden);

            scopeExists = recordCount > 0;
            memories = snapshot.Matches;
        }
        else
        {
            int? recordCap = grant is null ? null : CompanionAccess.MaximumContextRecords + 1;
            var candidatesTask = repository.GetCandidatesForProjectAsync(scope!.Key, cancellationToken, recordCap);
            var memoriesTask = memoryRepository.GetForProjectAsync(scope.Key, cancellationToken, recordCap);
            await Task.WhenAll(candidatesTask, memoriesTask);
            candidates = await candidatesTask;
            memories = await memoriesTask;
            recordCount = candidates.Count + memories.Count;
            if (grant is not null && recordCount > CompanionAccess.MaximumContextRecords)
                return new(overflow);
            if (grant is not null && !CompanionAccess.AllowsContext(grant, scope.Key, candidates, memories))
                return new(StatusCodes.Status403Forbidden);
        }

        if (!filtered && limit.HasValue)
        {
            memories = memories.OrderByDescending(memory => memory.SubmittedAtUtc)
                .ThenBy(memory => memory.Id, StringComparer.Ordinal).ToArray();
        }

        var context = composer.Compose(scope.Key, candidates, memories, remaining, filtered);
        var bytes = expanded ? null : JsonSerializer.SerializeToUtf8Bytes(context, jsonOptions.Value.SerializerOptions);
        if (grant is not null && bytes?.Length > CompanionAccess.MaximumContextBytes)
            return new(StatusCodes.Status413PayloadTooLarge);

        var abstention = RetrievalAbstention.None;
        if (context.Abstained)
        {
            abstention = (context.CurrentMemoriesOmittedByLimit, filtered, scopeExists, memories.Count) switch
            {
                (true, _, _, _) => RetrievalAbstention.MemoryLimit,
                (false, false, _, _) or (false, true, false, _) => RetrievalAbstention.EmptyScope,
                (false, true, true, _) or (false, true, _, > 0) => RetrievalAbstention.EmptyFilter,
                _ => RetrievalAbstention.CheckScope
            };
        }

        return new(StatusCodes.Status200OK, context, bytes)
        {
            RecordCount = recordCount,
            StartedAt = startedAt,
            Filtered = filtered,
            Abstention = abstention
        };
    }
}
