using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Api.Jobs;

public interface IVerificationEvidenceReader
{
    ValueTask<TrustedVerificationExamination> ExamineAsync(
        AgentMemoryRecord report,
        AgentMemoryRecord? target,
        DateTimeOffset examinedAtUtc,
        CancellationToken cancellationToken);
}

public sealed class AuthorizedSyntheticVerificationEvidenceReader : IVerificationEvidenceReader
{
    public const string SourceType = "memory-workbench-synthetic-verification-v1";
    public const string VerifierIdentity = "authorized-synthetic-fixture-verifier/v1";
    public const string VerifierPolicyVersion = "authorized-synthetic-fixture-policy/v1";
    private const string ResourceName = "MemoryWorkbench.Api.Jobs.Verification.authorized-synthetic-evidence.json";
    private const int MaximumArtifactBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IReadOnlyList<AuthorizedSyntheticVerificationArtifact> _artifacts;
    private readonly string _artifactSha256;

    public AuthorizedSyntheticVerificationEvidenceReader()
    {
        var assembly = typeof(AuthorizedSyntheticVerificationEvidenceReader).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded verification fixture '{ResourceName}' was not found.");
        if (stream.Length is <= 0 or > MaximumArtifactBytes)
        {
            throw new InvalidOperationException("The embedded verification fixture exceeds its bounded size.");
        }

        using var memory = new MemoryStream((int)stream.Length);
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        _artifactSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var document = JsonSerializer.Deserialize<AuthorizedSyntheticVerificationDocument>(bytes, JsonOptions)
            ?? throw new InvalidOperationException("The embedded verification fixture is empty.");
        if (!string.Equals(document.Format, SourceType, StringComparison.Ordinal)
            || document.Artifacts.Count == 0)
        {
            throw new InvalidOperationException("The embedded verification fixture has an unsupported format or no artifacts.");
        }

        _artifacts = document.Artifacts;
    }

    public ValueTask<TrustedVerificationExamination> ExamineAsync(
        AgentMemoryRecord report,
        AgentMemoryRecord? target,
        DateTimeOffset examinedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(report);
        if (report.Kind != AgentMemoryKind.VerificationEvidence
            || report.Authority != MemoryAuthority.AgentVerificationReport
            || !string.Equals(report.Evidence.SourceType, SourceType, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(Result(
                report,
                target,
                VerificationExaminationStatus.Unavailable,
                null,
                examinedAtUtc,
                "No authorized reader is registered for the report's evidence source type."));
        }

        var artifact = _artifacts.SingleOrDefault(candidate =>
            string.Equals(candidate.SourceId, report.Evidence.SourceId, StringComparison.Ordinal)
            && string.Equals(candidate.Locator, report.Evidence.Locator, StringComparison.Ordinal));
        if (artifact is null)
        {
            return ValueTask.FromResult(Result(
                report,
                target,
                VerificationExaminationStatus.Unavailable,
                null,
                examinedAtUtc,
                "The referenced artifact is not present in the authorized synthetic fixture."));
        }

        if (target is null
            || !string.Equals(report.RelatedMemoryId, target.Id, StringComparison.Ordinal)
            || !string.Equals(report.Project, target.Project, StringComparison.Ordinal)
            || !string.Equals(artifact.Project, target.Project, StringComparison.Ordinal)
            || !string.Equals(artifact.ClaimText, target.Text, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(Result(
                report,
                target,
                VerificationExaminationStatus.Rejected,
                null,
                examinedAtUtc,
                "The authorized artifact does not match the exact project, target id, and claim text boundary."));
        }

        var callerAgreement = report.VerificationOutcome == artifact.Outcome
            ? "The caller-reported outcome agrees with the artifact."
            : "The caller-reported outcome disagrees with the artifact and was not trusted.";
        return ValueTask.FromResult(Result(
            report,
            target,
            VerificationExaminationStatus.Examined,
            artifact.Outcome,
            examinedAtUtc,
            $"{artifact.Rationale} {callerAgreement}"));
    }

    private TrustedVerificationExamination Result(
        AgentMemoryRecord report,
        AgentMemoryRecord? target,
        VerificationExaminationStatus status,
        VerificationOutcome? outcome,
        DateTimeOffset examinedAtUtc,
        string explanation) => new()
        {
            ReportMemoryId = report.Id,
            TargetMemoryId = report.RelatedMemoryId ?? string.Empty,
            Status = status,
            Outcome = outcome,
            VerifierIdentity = VerifierIdentity,
            Evidence = report.Evidence,
            ArtifactSha256 = _artifactSha256,
            TargetContentSha256 = target is null
                ? string.Empty
                : TrustedVerificationIdentity.ClaimContentSha256(target.Text),
            VerifierPolicyVersion = VerifierPolicyVersion,
            ExaminedAtUtc = examinedAtUtc,
            Explanation = explanation
        };

    private sealed record AuthorizedSyntheticVerificationDocument
    {
        public required string Format { get; init; }
        public required IReadOnlyList<AuthorizedSyntheticVerificationArtifact> Artifacts { get; init; }
    }

    private sealed record AuthorizedSyntheticVerificationArtifact
    {
        public required string SourceId { get; init; }
        public required string Locator { get; init; }
        public required string Project { get; init; }
        public required string ClaimText { get; init; }
        public required VerificationOutcome Outcome { get; init; }
        public required string Rationale { get; init; }
    }
}
