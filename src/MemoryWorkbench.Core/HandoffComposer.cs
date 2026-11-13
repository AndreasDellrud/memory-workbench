namespace MemoryWorkbench.Core;

public sealed record HandoffSource(string ArchiveId, string SourceId, string Project, string Format, bool Synthetic);

public sealed record MailHandoff(
    IReadOnlyList<string> DeliveryEvidence,
    IReadOnlyList<string> ReceiptEvidence,
    IReadOnlyList<string> AcknowledgmentEvidence,
    IReadOnlyList<string> OwnershipEvidence,
    bool OwnershipAccepted);

public sealed record OwnerPauseHandoff(
    IReadOnlyList<string> Evidence,
    bool ResumeReported,
    string State);

public sealed record ProposedHandoff(
    HandoffSource Source,
    IReadOnlyList<KnowledgeCandidate> Findings,
    IReadOnlyList<KnowledgeCandidate> PendingReview,
    IReadOnlyList<KnowledgeCandidate> UnresolvedQuestions,
    MailHandoff Mail,
    OwnerPauseHandoff OwnerPause,
    string AcceptanceState,
    string Scope,
    string Uncertainty);

public sealed class HandoffComposer
{
    public ProposedHandoff Compose(
        HandoffSource source,
        IReadOnlyList<KnowledgeCandidate> candidates)
    {
        var accepted = candidates.Where(candidate => candidate.ReviewDecision == ReviewDecision.Accepted).ToArray();
        var pending = candidates.Where(candidate => candidate.ReviewDecision == ReviewDecision.Pending).ToArray();
        var resumeReported = accepted.Any(candidate => candidate.Category == CandidateCategory.OwnerResume);
        var pauseEvidence = candidates
            .Where(candidate => candidate.Category == CandidateCategory.OwnerPause)
            .Select(candidate => candidate.EvidenceLink)
            .ToArray();
        var pauseState = resumeReported
            ? "The source includes a reviewed owner-resume record; this handoff still grants no execution authority."
            : pauseEvidence.Length > 0
                ? "The source reports an owner pause and contains no reviewed owner-resume record."
                : "No owner-pause or owner-resume record was found in the parsed source; owner pause state is unknown.";
        var scope = source.Format == CodexRolloutParser.SupportedFormat
            ? $"Codex source-reported working directory {source.Project}; findings are scoped to that reported directory and source revision, with no execution authority."
            : source.Synthetic
                ? $"Source declares synthetic; findings are scoped to project {source.Project} and source revision, with no execution authority."
                : $"Findings are scoped to source-reported project {source.Project} and source revision, with no execution authority.";

        return new ProposedHandoff(
            source,
            accepted,
            pending,
            candidates.Where(candidate => candidate.Category == CandidateCategory.OpenQuestion).ToArray(),
            new MailHandoff(
                candidates.Where(candidate => candidate.Category == CandidateCategory.MailDelivery).Select(candidate => candidate.EvidenceLink).ToArray(),
                candidates.Where(candidate => candidate.Category == CandidateCategory.MailReceipt).Select(candidate => candidate.EvidenceLink).ToArray(),
                candidates.Where(candidate => candidate.Category == CandidateCategory.MailAcknowledgment).Select(candidate => candidate.EvidenceLink).ToArray(),
                candidates.Where(candidate => candidate.Category == CandidateCategory.OwnershipAcceptance).Select(candidate => candidate.EvidenceLink).ToArray(),
                accepted.Any(candidate => candidate.Category == CandidateCategory.OwnershipAcceptance)),
            new OwnerPauseHandoff(
                pauseEvidence,
                resumeReported,
                pauseState),
            "Proposed; not accepted as a successor handoff.",
            scope,
            "Source records are evidence candidates. Reported test outcomes, documentation, delivery, receipt, acknowledgment, readiness, and ownership remain distinct claims.");
    }
}
