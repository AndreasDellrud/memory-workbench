namespace MemoryWorkbench.Core;

public sealed class MemoryScopeChange
{
    public const int MaximumReasonLength = 1000;

    public static MemoryScopeChange Move(
        string? sourceScope, MemoryScopeKind? sourceScopeKind,
        string? targetScope, MemoryScopeKind? targetScopeKind, string? reason) =>
        new(ParseScope(sourceScope, sourceScopeKind), ParseScope(targetScope, targetScopeKind), reason);

    public static MemoryScopeChange Retire(string? sourceScope, MemoryScopeKind? sourceScopeKind, string? reason) =>
        new(ParseScope(sourceScope, sourceScopeKind), null, reason);

    private MemoryScopeChange(MemoryScope sourceScope, MemoryScope? targetScope, string? reason)
    {
        SourceScope = sourceScope;
        TargetScope = targetScope;
        if (TargetScope?.Key == SourceScope.Key)
            throw new ArgumentException("The target must be a different exact scope.", nameof(targetScope));
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaximumReasonLength || reason.Contains('\0'))
            throw new ArgumentException($"An audit reason of 1 to {MaximumReasonLength} characters is required.", nameof(reason));
        Reason = reason.Trim();
    }

    public MemoryScope SourceScope { get; }
    public MemoryScope? TargetScope { get; }
    public string Reason { get; }
    public string Transition => TargetScope is null ? "Retired" : "MovedScope";

    public bool CanApply(AgentMemoryRecord record, DateTimeOffset now) =>
        record.Kind == AgentMemoryKind.Observation
        && record.Authority == MemoryAuthority.AgentObservation
        && (TargetScope is null
            ? record.Lifecycle is not (MemoryLifecycle.Excluded or MemoryLifecycle.Superseded)
            : IsCurrentObservation(record, now));

    public AgentMemoryRecord CreateTarget(AgentMemoryRecord source, string targetMemoryId) => source with
    {
        Id = targetMemoryId,
        Project = (TargetScope ?? throw new InvalidOperationException("Retirement has no target scope.")).Key,
        Verification = MemoryVerification.Unverified,
        // These links refer to work or records in the source scope.
        RelatedMemoryId = null,
        LastCuratorRunId = null,
        LastVerifierRunId = null,
        DuplicateOfMemoryId = null,
        SupersededByMemoryId = null
    };

    public bool IsExactTarget(AgentMemoryRecord source, AgentMemoryRecord candidate, DateTimeOffset now) =>
        candidate.Project == TargetScope?.Key
        && candidate.Kind == AgentMemoryKind.Observation
        && candidate.Authority == MemoryAuthority.AgentObservation
        && IsCurrentObservation(candidate, now)
        && candidate.SubmissionId == source.SubmissionId
        && candidate.FactKey == source.FactKey
        && candidate.Text == source.Text
        && candidate.SubmittedBy == source.SubmittedBy
        && candidate.Evidence == source.Evidence
        && candidate.Uncertainty == source.Uncertainty
        && candidate.ValidUntilUtc == source.ValidUntilUtc
        && candidate.RelatedMemoryId is null;

    private static bool IsCurrentObservation(AgentMemoryRecord record, DateTimeOffset now) =>
        record.Lifecycle == MemoryLifecycle.Active
        && record.Verification is MemoryVerification.Unverified or MemoryVerification.Supported
        && (record.ValidUntilUtc is null || record.ValidUntilUtc > now);

    private static MemoryScope ParseScope(string? value, MemoryScopeKind? kind)
    {
        var scope = MemoryScope.ParseExact(value, kind);
        if (scope.Key.Any(char.IsControl))
            throw new ArgumentException("A scope cannot contain control characters.", nameof(value));
        return scope;
    }
}
