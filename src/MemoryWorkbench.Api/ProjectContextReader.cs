using System.Text.Json;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.Options;

namespace MemoryWorkbench.Api;

public sealed record ProjectContextReadResult(
    int StatusCode,
    ProjectKnowledgeContext? Context = null,
    byte[]? Json = null,
    string? Error = null);

/// <summary>Shared retrieval boundary for REST and MCP; a denied read never becomes abstention.</summary>
public sealed class ProjectContextReader(
    WorkbenchRepository repository,
    AgentMemoryRepository memoryRepository,
    ProjectContextComposer composer,
    RetrievalStatisticsWorker statistics,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions)
{
    internal void RecordSuccess(ProjectKnowledgeContext context, RetrievalChannel channel) =>
        statistics.Enqueue(context, channel);

    public Task<ProjectContextReadResult> ReadAsync(
        string? project,
        CompanionGrant? grant,
        CancellationToken cancellationToken) =>
        ReadAsync(project, null, grant, cancellationToken);

    public async Task<ProjectContextReadResult> ReadAsync(
        string? project,
        string? scopeKind,
        CompanionGrant? grant,
        CancellationToken cancellationToken)
    {
        if (!MemoryScope.TryParseOptionalKind(scopeKind, out var expectedKind, out var kindError))
            return new(StatusCodes.Status400BadRequest, Error: kindError);
        if (!MemoryScope.TryParse(project, expectedKind, out var scope, out var scopeError))
            return new(StatusCodes.Status400BadRequest, Error: scopeError);
        if (grant is not null && !grant.AllowsScope(project!))
            return new(StatusCodes.Status403Forbidden);

        int? limit = grant is null ? null : CompanionAccess.MaximumContextRecords + 1;
        var candidatesTask = repository.GetCandidatesForProjectAsync(scope!.Key, cancellationToken, limit);
        var memoriesTask = memoryRepository.GetForProjectAsync(scope.Key, cancellationToken, limit);
        await Task.WhenAll(candidatesTask, memoriesTask);
        var candidates = await candidatesTask;
        var memories = await memoriesTask;
        if (grant is not null && candidates.Count + memories.Count > CompanionAccess.MaximumContextRecords)
            return new(StatusCodes.Status413PayloadTooLarge);
        if (grant is not null && !CompanionAccess.AllowsContext(grant, scope.Key, candidates, memories))
            return new(StatusCodes.Status403Forbidden);

        var context = composer.Compose(scope.Key, candidates, memories);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(context, jsonOptions.Value.SerializerOptions);
        if (grant is not null && bytes.Length > CompanionAccess.MaximumContextBytes)
            return new(StatusCodes.Status413PayloadTooLarge);

        return new(StatusCodes.Status200OK, context, bytes);
    }
}
