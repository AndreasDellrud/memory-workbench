namespace MemoryWorkbench.Core;

public enum CandidateCategory
{
    Request,
    Assertion,
    ReportedTestResult,
    Correction,
    MailDelivery,
    MailReceipt,
    MailAcknowledgment,
    OwnershipAcceptance,
    OwnerPause,
    OwnerResume,
    PeerReadiness,
    DocumentedGuidance,
    UntrustedSourceContent,
    OpenQuestion
}

public enum ReviewDecision
{
    Pending,
    Accepted,
    Rejected
}

public enum ClaimValidity
{
    CurrentInSource,
    SupersededInSource
}

public enum EvidenceLevel
{
    SourceAssertion,
    ReportedTestResult,
    DocumentationOnly,
    UntrustedText
}

public sealed record KnowledgeCandidate
{
    public required string Id { get; init; }
    public required string ArchiveId { get; init; }
    public required string SourceId { get; init; }
    public required string Project { get; init; }
    public required string SourceFormat { get; init; }
    public required string SourceRecordId { get; init; }
    public required int SourceSequence { get; init; }
    public required string Actor { get; init; }
    public required CandidateCategory Category { get; init; }
    public required string Text { get; init; }
    public required string EvidenceLink { get; init; }
    public required IReadOnlyList<string> EvidenceRecordIds { get; init; }
    public required IReadOnlyList<string> SupersedesCandidateIds { get; init; }
    public required IReadOnlyList<string> SupersededByCandidateIds { get; init; }
    public required ClaimValidity Validity { get; init; }
    public required EvidenceLevel EvidenceLevel { get; init; }
    public required ReviewDecision ReviewDecision { get; init; }
    public bool? ReportedTestPassed { get; init; }
    public string? Revision { get; init; }
    public string? MessageId { get; init; }
    public DateTimeOffset? ReviewedAtUtc { get; init; }
    public string? ReviewedBy { get; init; }
}
