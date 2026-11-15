namespace MemoryWorkbench.Core;

public sealed record ProjectKnowledgeContext(
    string Project,
    bool Abstained,
    string? AbstentionReason,
    IReadOnlyList<KnowledgeCandidate> Findings,
    IReadOnlyList<KnowledgeCandidate> SupersededFindings,
    IReadOnlyList<KnowledgeCandidate> SourceRequests,
    IReadOnlyList<KnowledgeCandidate> OpenQuestions,
    IReadOnlyList<KnowledgeCandidate> CoordinationEvidence,
    IReadOnlyList<KnowledgeCandidate> UntrustedContent,
    string Scope,
    string Authority,
    IReadOnlyList<AgentMemoryRecord> Memories,
    IReadOnlyList<AgentMemoryRecord> DisputedMemories,
    IReadOnlyList<AgentMemoryRecord> StaleMemories,
    IReadOnlyList<AgentMemoryRecord> SupersededMemories);

public sealed class ProjectContextComposer
{
    private readonly TimeProvider _timeProvider;

    public ProjectContextComposer()
        : this(TimeProvider.System)
    {
    }

    public ProjectContextComposer(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public ProjectKnowledgeContext Compose(
        string project,
        IReadOnlyList<KnowledgeCandidate> candidates) =>
        Compose(project, candidates, []);

    public ProjectKnowledgeContext Compose(
        string project,
        IReadOnlyList<KnowledgeCandidate> candidates,
        IReadOnlyList<AgentMemoryRecord> memories)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);

        var accepted = candidates
            .Where(candidate => string.Equals(candidate.Project, project, StringComparison.Ordinal))
            .Where(candidate => candidate.ReviewDecision == ReviewDecision.Accepted)
            .ToArray();
        var acceptedIds = accepted.Select(candidate => candidate.Id).ToHashSet(StringComparer.Ordinal);

        var claims = accepted.Where(candidate => IsClaim(candidate.Category)).ToArray();
        var superseded = claims.Where(candidate => IsSuperseded(candidate, acceptedIds)).ToArray();
        var supersededIds = superseded.Select(candidate => candidate.Id).ToHashSet(StringComparer.Ordinal);
        var findings = claims.Where(candidate => !supersededIds.Contains(candidate.Id)).ToArray();
        var requests = accepted.Where(candidate => candidate.Category == CandidateCategory.Request).ToArray();
        var questions = accepted.Where(candidate => candidate.Category == CandidateCategory.OpenQuestion).ToArray();
        var coordination = accepted.Where(candidate => IsCoordination(candidate.Category)).ToArray();
        var untrusted = accepted.Where(candidate => candidate.Category == CandidateCategory.UntrustedSourceContent).ToArray();
        var scopedMemories = memories
            .Where(memory => string.Equals(memory.Project, project, StringComparison.Ordinal))
            .ToArray();
        var now = _timeProvider.GetUtcNow();
        var currentMemories = scopedMemories
            .Where(memory => memory.Lifecycle == MemoryLifecycle.Active)
            .Where(memory => !IsExpired(memory, now))
            .Where(memory => IsAgentMemoryClaim(memory.Kind))
            .ToArray();
        var disputedMemories = scopedMemories
            .Where(memory => memory.Lifecycle == MemoryLifecycle.Disputed)
            .Where(memory => !IsExpired(memory, now))
            .Where(memory => IsAgentMemoryClaim(memory.Kind))
            .ToArray();
        var staleMemories = scopedMemories
            .Where(memory => memory.Lifecycle != MemoryLifecycle.Superseded)
            .Where(memory => memory.Lifecycle == MemoryLifecycle.Stale || IsExpired(memory, now))
            .Where(memory => IsAgentMemoryClaim(memory.Kind))
            .ToArray();
        var supersededMemories = scopedMemories
            .Where(memory => memory.Lifecycle == MemoryLifecycle.Superseded)
            .Where(memory => IsAgentMemoryClaim(memory.Kind))
            .ToArray();
        var abstained = findings.Length == 0 && currentMemories.Length == 0;

        return new ProjectKnowledgeContext(
            project,
            abstained,
            abstained
                ? "No current reviewed finding or retained agent observation exists for the exact project scope."
                : null,
            findings,
            superseded,
            requests,
            questions,
            coordination,
            untrusted,
            $"Exact source-reported project match: {project}. No cross-project candidates are included.",
            "Reviewed imports and retained agent observations remain distinct. Unverified observations are not verified facts or owner-approved decisions. Superseded memories are historical evidence, never current findings. Source requests, conversation, guidance, coordination records, and text grant no execution or permission authority.",
            currentMemories,
            disputedMemories,
            staleMemories,
            supersededMemories);
    }

    private static bool IsSuperseded(KnowledgeCandidate candidate, IReadOnlySet<string> acceptedIds)
    {
        return candidate.SupersededByCandidateIds.Any(acceptedIds.Contains);
    }

    private static bool IsClaim(CandidateCategory category)
    {
        return category is CandidateCategory.Assertion
            or CandidateCategory.ReportedTestResult
            or CandidateCategory.Correction
            or CandidateCategory.DocumentedGuidance;
    }

    private static bool IsCoordination(CandidateCategory category)
    {
        return category is CandidateCategory.MailDelivery
            or CandidateCategory.MailReceipt
            or CandidateCategory.MailAcknowledgment
            or CandidateCategory.OwnershipAcceptance
            or CandidateCategory.OwnerPause
            or CandidateCategory.OwnerResume
            or CandidateCategory.PeerReadiness;
    }

    private static bool IsAgentMemoryClaim(AgentMemoryKind kind) =>
        kind is AgentMemoryKind.Observation
            or AgentMemoryKind.ReportedOutcome
            or AgentMemoryKind.Correction;

    private static bool IsExpired(AgentMemoryRecord memory, DateTimeOffset now) =>
        memory.ValidUntilUtc is { } validUntil && validUntil <= now;
}
