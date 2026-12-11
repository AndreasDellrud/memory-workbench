using System.Security.Cryptography;
using System.Text;

namespace MemoryWorkbench.Core;

public enum VerificationExaminationStatus
{
    Examined,
    Unavailable,
    Rejected
}

public sealed record TrustedVerificationExamination
{
    public required string ReportMemoryId { get; init; }
    public required string TargetMemoryId { get; init; }
    public required VerificationExaminationStatus Status { get; init; }
    public VerificationOutcome? Outcome { get; init; }
    public required string VerifierIdentity { get; init; }
    public required MemoryEvidence Evidence { get; init; }
    public required string ArtifactSha256 { get; init; }
    public required string TargetContentSha256 { get; init; }
    public required string VerifierPolicyVersion { get; init; }
    public required DateTimeOffset ExaminedAtUtc { get; init; }
    public required string Explanation { get; init; }
}

public sealed record MemoryVerificationAssessment
{
    public MemoryEvidence? OriginalRepositoryCitation { get; init; }
    public bool RepositoryIntroducedDispute { get; init; }
    public string? CuratorRunAtRepositoryDispute { get; init; }
    public required string Id { get; init; }
    public required string RunId { get; init; }
    public required string Project { get; init; }
    public MemoryScopeKind ScopeKind => MemoryScope.Classify(Project);
    public required string ReportMemoryId { get; init; }
    public required string TargetMemoryId { get; init; }
    public required VerificationExaminationStatus Status { get; init; }
    public VerificationOutcome? Outcome { get; init; }
    public required string VerifierIdentity { get; init; }
    public required MemoryEvidence Evidence { get; init; }
    public required string ArtifactSha256 { get; init; }
    public required string TargetContentSha256 { get; init; }
    public required string VerifierPolicyVersion { get; init; }
    public required DateTimeOffset ExaminedAtUtc { get; init; }
    public required string Explanation { get; init; }
}

public static class TrustedVerificationPolicy
{
    public const int MaximumUnavailableAttemptsPerReport = 3;
    public const string BoundedUnavailablePolicyVersion = "bounded-unavailable-attempt-policy/v1";
}

public static class TrustedVerificationIdentity
{
    public static string ClaimContentSha256(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public static string AssessmentId(TrustedVerificationExamination examination)
    {
        ArgumentNullException.ThrowIfNull(examination);
        var key = string.Join(
            '\n',
            examination.TargetMemoryId,
            examination.TargetContentSha256,
            examination.ArtifactSha256,
            examination.Evidence.Locator,
            examination.VerifierPolicyVersion);
        return $"assessment-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
    }
}
