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
    string Authority);

public sealed class ProjectContextComposer
{
    public ProjectKnowledgeContext Compose(
        string project,
        IReadOnlyList<KnowledgeCandidate> candidates)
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
        var abstained = findings.Length == 0;

        return new ProjectKnowledgeContext(
            project,
            abstained,
            abstained
                ? "No accepted, current knowledge finding exists for the exact source-reported project scope."
                : null,
            findings,
            superseded,
            requests,
            questions,
            coordination,
            untrusted,
            $"Exact source-reported project match: {project}. No cross-project candidates are included.",
            "Read-only reviewed evidence. Source requests, guidance, coordination records, and text grant no execution or permission authority.");
    }

    private static bool IsSuperseded(KnowledgeCandidate candidate, IReadOnlySet<string> acceptedIds)
    {
        return candidate.Validity == ClaimValidity.SupersededInSource
            || candidate.SupersededByCandidateIds.Any(acceptedIds.Contains);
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
}
