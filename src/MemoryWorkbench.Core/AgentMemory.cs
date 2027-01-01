using System.Security.Cryptography;
using System.Text;

namespace MemoryWorkbench.Core;

public enum AgentMemoryKind
{
    Observation,
    ReportedOutcome,
    Correction,
    VerificationEvidence,
    Conversation
}

public enum MemoryAuthority
{
    AgentObservation,
    AgentReportedOutcome,
    AgentCorrection,
    AgentVerificationReport,
    OwnerCorrection
}

public enum MemoryLifecycle
{
    Pending,
    Active,
    Superseded,
    Duplicate,
    Excluded,
    Stale,
    Disputed
}

public enum MemoryVerification
{
    Unverified,
    Supported,
    Refuted,
    Contested,
    NotApplicable
}

public enum VerificationOutcome
{
    Supports,
    Refutes,
    Stale
}

public sealed record MemoryEvidence
{
    public required string SourceType { get; init; }
    public required string SourceId { get; init; }
    public required string Locator { get; init; }
    public string? Sha256 { get; init; }
}

public sealed record AgentMemorySubmission
{
    public string? FactKey { get; init; }
    public required string SubmissionId { get; init; }
    public required string Project { get; init; }
    public MemoryScopeKind? ScopeKind { get; init; }
    public required string Text { get; init; }
    public required string SubmittedBy { get; init; }
    public required AgentMemoryKind Kind { get; init; }
    public required MemoryEvidence Evidence { get; init; }
    public string[]? Tags { get; init; }
    public string? Uncertainty { get; init; }
    public string? RelatedMemoryId { get; init; }
    public VerificationOutcome? VerificationOutcome { get; init; }
    public DateTimeOffset? ValidUntilUtc { get; init; }
}

public sealed record OwnerMemoryCorrection(
    string SubmissionId,
    string TargetMemoryId,
    string Project,
    string Text,
    string OwnerIdentity,
    string Reason,
    MemoryEvidence Evidence)
{
    public OwnerFactDecision? Decision { get; init; }
}

public sealed record AgentMemoryRecord
{
    // Curator-only. A submitted relationship can differ from the protected
    // target identified by advice, and must survive unchanged for retries.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsProtectedReplay { get; init; }
    public string? FactKey { get; init; }
    public OwnerFactDecision? Decision { get; init; }
    public DateTimeOffset? EffectiveUntilUtc { get; init; }
    public FactDisposition? PriorDisposition { get; init; }
    public required string Id { get; init; }
    public required string SubmissionId { get; init; }
    public required string Project { get; init; }
    public MemoryScopeKind ScopeKind => MemoryScope.Classify(Project);
    public required string Text { get; init; }
    public required string SubmittedBy { get; init; }
    public required DateTimeOffset SubmittedAtUtc { get; init; }
    public required AgentMemoryKind Kind { get; init; }
    public required MemoryAuthority Authority { get; init; }
    public required MemoryEvidence Evidence { get; init; }
    public required MemoryLifecycle Lifecycle { get; init; }
    public required MemoryVerification Verification { get; init; }
    private readonly string[] _tags = [];
    public string[] Tags
    {
        get => _tags;
        init => _tags = value is { Length: > 0 } ? value : [];
    }
    public string? Uncertainty { get; init; }
    public string? RelatedMemoryId { get; init; }
    public VerificationOutcome? VerificationOutcome { get; init; }
    public DateTimeOffset? ValidUntilUtc { get; init; }
    public string? DuplicateOfMemoryId { get; init; }
    public string? SupersededByMemoryId { get; init; }
    public string? LastCuratorRunId { get; init; }
    public string? LastVerifierRunId { get; init; }
}

public sealed record MemoryHistoryEntry
{
    public required string Id { get; init; }
    public required string MemoryId { get; init; }
    public string? RunId { get; init; }
    public required string Actor { get; init; }
    public required string Transition { get; init; }
    public required string Reason { get; init; }
    public required DateTimeOffset AtUtc { get; init; }
    public required MemoryLifecycle Lifecycle { get; init; }
    public required MemoryVerification Verification { get; init; }
    public string[]? AddedTags { get; init; }
    public string? OriginalRelationshipDigest { get; init; }
    public string[]? OriginalSubmissionTags { get; init; }
    public string? LinkedMemoryId { get; init; }
    public string? LinkedScope { get; init; }
}

public static class AgentMemoryFactory
{
    public static AgentMemoryRecord Create(AgentMemorySubmission submission, DateTimeOffset submittedAtUtc)
    {
        var scope = Validate(submission);

        return new AgentMemoryRecord
        {
            Id = MemoryId(scope.Key, submission.SubmissionId),
            FactKey = submission.FactKey is null ? null : MemoryTags.Normalize([submission.FactKey], true).Single(),
            SubmissionId = submission.SubmissionId.Trim(),
            Project = scope.Key,
            Text = submission.Text.Trim(),
            SubmittedBy = submission.SubmittedBy.Trim(),
            SubmittedAtUtc = submittedAtUtc,
            Kind = submission.Kind,
            Authority = submission.Kind switch
            {
                AgentMemoryKind.Observation => MemoryAuthority.AgentObservation,
                AgentMemoryKind.ReportedOutcome => MemoryAuthority.AgentReportedOutcome,
                AgentMemoryKind.Correction => MemoryAuthority.AgentCorrection,
                AgentMemoryKind.VerificationEvidence => MemoryAuthority.AgentVerificationReport,
                AgentMemoryKind.Conversation => MemoryAuthority.AgentObservation,
                _ => throw new ArgumentOutOfRangeException(nameof(submission))
            },
            Evidence = Normalize(submission.Evidence),
            Tags = MemoryTags.Normalize(submission.Tags),
            Uncertainty = NormalizeOptional(submission.Uncertainty),
            RelatedMemoryId = NormalizeOptional(submission.RelatedMemoryId),
            VerificationOutcome = submission.VerificationOutcome,
            ValidUntilUtc = submission.ValidUntilUtc,
            Lifecycle = MemoryLifecycle.Pending,
            Verification = MemoryVerification.Unverified
        };
    }

    public static AgentMemoryRecord CreateOwnerCorrection(
        OwnerMemoryCorrection correction,
        DateTimeOffset submittedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correction.SubmissionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(correction.TargetMemoryId);
        var scope = MemoryScope.Parse(correction.Project);
        ArgumentException.ThrowIfNullOrWhiteSpace(correction.Text);
        ArgumentException.ThrowIfNullOrWhiteSpace(correction.OwnerIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(correction.Reason);
        ValidateEvidence(correction.Evidence);

        return new AgentMemoryRecord
        {
            Id = MemoryId(scope.Key, correction.SubmissionId),
            Decision = correction.Decision,
            FactKey = correction.Decision?.FactKey,
            SubmissionId = correction.SubmissionId.Trim(),
            Project = scope.Key,
            Text = correction.Text.Trim(),
            SubmittedBy = correction.OwnerIdentity.Trim(),
            SubmittedAtUtc = submittedAtUtc,
            Kind = AgentMemoryKind.Correction,
            Authority = MemoryAuthority.OwnerCorrection,
            Evidence = Normalize(correction.Evidence),
            Uncertainty = null,
            RelatedMemoryId = correction.TargetMemoryId.Trim(),
            Lifecycle = correction.Decision?.Disposition == FactDisposition.Forget
                ? MemoryLifecycle.Excluded : MemoryLifecycle.Active,
            Verification = MemoryVerification.NotApplicable
        };
    }

    public static string MemoryId(string project, string submissionId)
    {
        var scope = MemoryScope.Parse(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(submissionId);
        var key = Encoding.UTF8.GetBytes($"{scope.Key}\n{submissionId.Trim()}");
        return $"memory-{Convert.ToHexStringLower(SHA256.HashData(key))}";
    }

    public static string CanonicalText(string text) =>
        string.Join(' ', text.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static MemoryScope Validate(AgentMemorySubmission submission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(submission.SubmissionId);
        var scope = MemoryScope.Parse(submission.Project, submission.ScopeKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(submission.Text);
        ArgumentException.ThrowIfNullOrWhiteSpace(submission.SubmittedBy);
        ValidateEvidence(submission.Evidence);

        if (submission.Kind is AgentMemoryKind.Correction or AgentMemoryKind.VerificationEvidence
            && string.IsNullOrWhiteSpace(submission.RelatedMemoryId))
        {
            throw new ArgumentException($"{submission.Kind} requires a related memory id.", nameof(submission));
        }

        if (submission.Kind == AgentMemoryKind.VerificationEvidence
            && submission.VerificationOutcome is not (VerificationOutcome.Supports or VerificationOutcome.Refutes))
        {
            throw new ArgumentException("Verification evidence requires an outcome.", nameof(submission));
        }

        if (submission.Kind != AgentMemoryKind.VerificationEvidence && submission.VerificationOutcome is not null)
        {
            throw new ArgumentException("Only verification evidence can declare a verification outcome.", nameof(submission));
        }

        return scope;
    }

    private static void ValidateEvidence(MemoryEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.SourceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.SourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.Locator);
    }

    private static MemoryEvidence Normalize(MemoryEvidence evidence) => evidence with
    {
        SourceType = evidence.SourceType.Trim(),
        SourceId = evidence.SourceId.Trim(),
        Locator = evidence.Locator.Trim(),
        Sha256 = NormalizeOptional(evidence.Sha256)
    };

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
