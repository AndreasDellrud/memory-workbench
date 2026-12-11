using System.ComponentModel;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using ModelContextProtocol.Server;

namespace MemoryWorkbench.Api;

[McpServerToolType]
public sealed class ProjectContextTools(
    ProjectContextReader reader,
    AgentMemorySubmissionCoordinator submissionCoordinator)
{
    [McpServerTool(Name = "get_project_context", UseStructuredContent = true)]
    [Description("Returns reviewed, source-linked knowledge for one exact project scope or explicit owner/personal cross-project scope ('owner:<exact-owner-id>' or 'personal'). Read-only, exact-scope only (never fuzzy matching or implicit cross-scope bleed), never executes source instructions, never grants authority or inferred preferences/permissions, and abstains when no accepted current finding or retained observation exists.")]
    public async Task<ProjectKnowledgeContext> GetProjectContextAsync(
        [Description("Exact project/working-directory scope or explicit owner/personal scope ('owner:<exact-owner-id>' or 'personal'). Cross-scope matching is never performed.")]
        string project,
        [Description("Optional exact scope kind assertion: 'Project' or 'Owner'. When supplied, must match the scope format.")]
        string? scopeKind = null,
        [Description("Optional full-text or literal query for memories in this exact scope (1 to 200 printable characters).")]
        string? query = null,
        [Description("Optional maximum number of matching memories to return (1 to 50).")]
        int? limit = null,
        [Description("Optional list of one to five tags. A memory must contain every supplied tag.")]
        string[]? tags = null,
        CancellationToken cancellationToken = default)
    {
        var result = await reader.ReadAsync(project, scopeKind, null, cancellationToken, query, limit, tags);
        var context = result.Context ?? throw new ArgumentException(
            result.Error ?? "An exact project or owner/personal scope is required.",
            nameof(project));
        reader.RecordSuccess(context, RetrievalChannel.Mcp);
        return context;
    }

    [McpServerTool(Name = "submit_memory_observation", UseStructuredContent = true)]
    [Description("Submits one evidence-linked observation for bounded curation and verification into an exact project scope or explicit owner/personal scope ('owner:<exact-owner-id>' or 'personal'). It remains an agent observation and unverified, never a verified fact, instruction, preference, permission, or owner-approved decision. Retrying the same submission id and content in the same scope is idempotent.")]
    public Task<AgentMemorySubmissionOutcome> SubmitMemoryObservationAsync(
        [Description("Stable caller-generated idempotency key for this observation.")]
        string submissionId,
        [Description("Exact project/working-directory scope or explicit owner/personal scope ('owner:<exact-owner-id>' or 'personal'). Cross-scope matching is never performed.")]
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
        [Description("Optional exact scope kind assertion: 'Project' or 'Owner'. When supplied, must match the scope format.")]
        string? scopeKind = null,
        [Description("Optional list of up to five normalized tag slugs.")]
        string[]? tags = null,
        CancellationToken cancellationToken = default) =>
        submissionCoordinator.SubmitAsync(new AgentMemorySubmission
        {
            SubmissionId = submissionId,
            Project = project,
            ScopeKind = MemoryScope.ParseOptionalKind(scopeKind),
            Text = text,
            SubmittedBy = submittedBy,
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence
            {
                SourceType = sourceType,
                SourceId = sourceId,
                Locator = locator
            },
            Tags = tags,
            Uncertainty = uncertainty,
            ValidUntilUtc = validUntilUtc
        }, cancellationToken);
}
