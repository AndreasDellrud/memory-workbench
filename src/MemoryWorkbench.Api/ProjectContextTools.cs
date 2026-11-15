using System.ComponentModel;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using ModelContextProtocol.Server;

namespace MemoryWorkbench.Api;

[McpServerToolType]
public sealed class ProjectContextTools(
    WorkbenchRepository repository,
    AgentMemoryRepository memoryRepository,
    ProjectContextComposer composer,
    AgentMemorySubmissionCoordinator submissionCoordinator)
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
        var candidatesTask = repository.GetCandidatesForProjectAsync(scope, cancellationToken);
        var memoriesTask = memoryRepository.GetForProjectAsync(scope, cancellationToken);
        await Task.WhenAll(candidatesTask, memoriesTask);
        return composer.Compose(scope, await candidatesTask, await memoriesTask);
    }

    [McpServerTool(Name = "submit_memory_observation", UseStructuredContent = true)]
    [Description("Submits one evidence-linked observation for bounded curation and verification. It remains an agent observation, not a verified fact, instruction, preference, permission, or owner-approved decision. Retrying the same submission id and content is idempotent.")]
    public Task<AgentMemorySubmissionOutcome> SubmitMemoryObservationAsync(
        [Description("Stable caller-generated idempotency key for this observation.")]
        string submissionId,
        [Description("Exact project or working-directory scope. Cross-project matching is not performed.")]
        string project,
        [Description("The observation text. Banter or conversational content must not be submitted as an observation.")]
        string text,
        [Description("Submitting agent or session identity; this does not grant owner authority.")]
        string submittedBy,
        [Description("Evidence source type, for example agent-session or test-run.")]
        string sourceType,
        [Description("Stable evidence source identity.")]
        string sourceId,
        [Description("Location inside the evidence source, for example turn/42 or test/result/7.")]
        string locator,
        [Description("Known limits or uncertainty. Omit only when none was reported.")]
        string? uncertainty = null,
        [Description("Optional expiry for time-sensitive observations.")]
        DateTimeOffset? validUntilUtc = null,
        CancellationToken cancellationToken = default) =>
        submissionCoordinator.SubmitAsync(new AgentMemorySubmission
        {
            SubmissionId = submissionId,
            Project = project,
            Text = text,
            SubmittedBy = submittedBy,
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence
            {
                SourceType = sourceType,
                SourceId = sourceId,
                Locator = locator
            },
            Uncertainty = uncertainty,
            ValidUntilUtc = validUntilUtc
        }, cancellationToken);
}
