using System.Text.Json;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.Options;

namespace MemoryWorkbench.Api;

public sealed record ProjectContextReadResult(int StatusCode, ProjectKnowledgeContext? Context = null, byte[]? Json = null);

/// <summary>Shared retrieval boundary for REST and MCP; a denied read never becomes abstention.</summary>
public sealed class ProjectContextReader(
    WorkbenchRepository repository,
    AgentMemoryRepository memoryRepository,
    ProjectContextComposer composer,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions)
{
    public async Task<ProjectContextReadResult> ReadAsync(string? project, CompanionGrant? grant, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(project) || project.Length > 4096)
            return new(StatusCodes.Status400BadRequest);
        if (grant is not null && project != grant.Project)
            return new(StatusCodes.Status403Forbidden);

        int? limit = grant is null ? null : CompanionAccess.MaximumContextRecords + 1;
        var candidatesTask = repository.GetCandidatesForProjectAsync(project.Trim(), cancellationToken, limit);
        var memoriesTask = memoryRepository.GetForProjectAsync(project.Trim(), cancellationToken, limit);
        await Task.WhenAll(candidatesTask, memoriesTask);
        var candidates = await candidatesTask;
        var memories = await memoriesTask;
        if (grant is not null && candidates.Count + memories.Count > CompanionAccess.MaximumContextRecords)
            return new(StatusCodes.Status413PayloadTooLarge);
        if (grant is not null && !CompanionAccess.AllowsContext(grant, candidates, memories))
            return new(StatusCodes.Status403Forbidden);

        var context = composer.Compose(project.Trim(), candidates, memories);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(context, jsonOptions.Value.SerializerOptions);
        return grant is not null && bytes.Length > CompanionAccess.MaximumContextBytes
            ? new(StatusCodes.Status413PayloadTooLarge)
            : new(StatusCodes.Status200OK, context, bytes);
    }
}
