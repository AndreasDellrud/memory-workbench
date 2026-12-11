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
    internal void RecordSuccess(ProjectContextReadResult result, RetrievalChannel channel) =>
        statistics.Enqueue(result.Context!, channel, new RetrievalMeasurement(
            Stopwatch.GetElapsedTime(result.StartedAt), result.Filtered, result.Context!.Truncated, result.Abstention));

    public Task<ProjectContextReadResult> ReadAsync(
        string? project,
        CompanionGrant? grant,
        CancellationToken cancellationToken) =>
        ReadAsync(project, null, grant, cancellationToken);

    public async Task<ProjectContextReadResult> ReadAsync(
        string? project,
        string? scopeKind,
        CompanionGrant? grant,
        CancellationToken cancellationToken,
        string? query = null,
        int? limit = null,
        string[]? tags = null)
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
        bool? scopeExists = null;
        IReadOnlyList<KnowledgeCandidate> candidates = [];
        IReadOnlyList<AgentMemoryRecord> memories;
        if (grant is null && filtered)
        {
            memories = await memoryRepository.SearchForProjectAsync(scope!.Key, query?.Trim(), normalizedTags, cancellationToken);
        }
        else if (grant is not null && filtered)
        {
            var snapshot = await memoryRepository.GetRankedSnapshotAsync(scope!.Key, query?.Trim(), normalizedTags,
                CompanionAccess.MaximumContextRecords, cancellationToken);
            if (snapshot.Candidates.Count + snapshot.Memories.Count > CompanionAccess.MaximumContextRecords)
                return new(StatusCodes.Status413PayloadTooLarge);
            if (!CompanionAccess.AllowsContext(grant, scope.Key, snapshot.Candidates, snapshot.Memories))
                return new(StatusCodes.Status403Forbidden);

            scopeExists = snapshot.Candidates.Count + snapshot.Memories.Count > 0;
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
            if (grant is not null && candidates.Count + memories.Count > CompanionAccess.MaximumContextRecords)
                return new(StatusCodes.Status413PayloadTooLarge);
            if (grant is not null && !CompanionAccess.AllowsContext(grant, scope.Key, candidates, memories))
                return new(StatusCodes.Status403Forbidden);
        }

        if (!filtered && limit.HasValue)
        {
            memories = memories.OrderByDescending(memory => memory.SubmittedAtUtc)
                .ThenBy(memory => memory.Id, StringComparer.Ordinal).ToArray();
        }

        var context = composer.Compose(scope.Key, candidates, memories, limit, filtered);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(context, jsonOptions.Value.SerializerOptions);
        if (grant is not null && bytes.Length > CompanionAccess.MaximumContextBytes)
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
            StartedAt = startedAt,
            Filtered = filtered,
            Abstention = abstention
        };
    }
}
