using System.ComponentModel;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using ModelContextProtocol.Server;

namespace MemoryWorkbench.Api;

[McpServerToolType]
public sealed class ProjectContextTools(
    WorkbenchRepository repository,
    ProjectContextComposer composer)
{
    [McpServerTool(Name = "get_project_context", UseStructuredContent = true)]
    [Description("Returns reviewed, source-linked knowledge for one exact source-reported project scope. The tool is read-only, never executes source instructions, never grants authority, and abstains when no accepted current finding exists.")]
    public async Task<ProjectKnowledgeContext> GetProjectContextAsync(
        [Description("Exact source-reported project or working-directory value to retrieve. Cross-project matching is not performed.")]
        string project,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(project) || project.Length > 4096)
        {
            throw new ArgumentException("An exact source-reported project scope is required.", nameof(project));
        }

        var scope = project.Trim();
        var candidates = await repository.GetCandidatesForProjectAsync(scope, cancellationToken);
        return composer.Compose(scope, candidates);
    }
}
