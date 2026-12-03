using MemoryWorkbench.Core;
using MemoryWorkbench.Api.Jobs;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed class AuthorizedSyntheticVerificationEvidenceReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly AuthorizedSyntheticVerificationEvidenceReader _reader = new();

    [Theory]
    [InlineData("continuity-support", "checks/continuity/support", VerificationOutcome.Supports)]
    [InlineData("continuity-refute", "checks/continuity/refute", VerificationOutcome.Refutes)]
    public async Task Reads_an_authorized_artifact_and_returns_its_outcome(
        string sourceId,
        string locator,
        VerificationOutcome expectedOutcome)
    {
        var claim = Claim("The authorized synthetic continuity check passed.");
        var report = Report(claim, sourceId, locator, VerificationOutcome.Supports);

        var examination = await _reader.ExamineAsync(report, claim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Examined, examination.Status);
        Assert.Equal(expectedOutcome, examination.Outcome);
        Assert.Equal(AuthorizedSyntheticVerificationEvidenceReader.VerifierIdentity, examination.VerifierIdentity);
        Assert.Equal(64, examination.ArtifactSha256.Length);
        if (expectedOutcome == VerificationOutcome.Refutes)
        {
            Assert.Contains("disagrees", examination.Explanation);
        }
    }

    [Fact]
    public async Task Caller_verdict_and_hash_cannot_override_the_authorized_artifact()
    {
        const string callerHash = "caller-claimed-hash";
        var claim = Claim("The authorized synthetic continuity check passed.");
        var report = Report(
            claim,
            "continuity-refute",
            "checks/continuity/refute",
            VerificationOutcome.Supports) with
        {
            Evidence = new MemoryEvidence
            {
                SourceType = AuthorizedSyntheticVerificationEvidenceReader.SourceType,
                SourceId = "continuity-refute",
                Locator = "checks/continuity/refute",
                Sha256 = callerHash
            }
        };

        var examination = await _reader.ExamineAsync(report, claim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Examined, examination.Status);
        Assert.Equal(VerificationOutcome.Refutes, examination.Outcome);
        Assert.NotEqual(callerHash, examination.ArtifactSha256);
        Assert.Contains("was not trusted", examination.Explanation);
    }

    [Fact]
    public async Task Unknown_artifact_is_unavailable_and_does_not_invent_an_outcome()
    {
        var claim = Claim("The authorized synthetic continuity check passed.");
        var report = Report(claim, "missing", "checks/missing", VerificationOutcome.Supports);

        var examination = await _reader.ExamineAsync(report, claim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Unavailable, examination.Status);
        Assert.Null(examination.Outcome);
    }

    [Fact]
    public async Task Exact_artifact_rejects_a_different_project_or_claim()
    {
        var claim = Claim("A different claim.");
        var report = Report(
            claim,
            "continuity-support",
            "checks/continuity/support",
            VerificationOutcome.Supports);

        var examination = await _reader.ExamineAsync(report, claim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Rejected, examination.Status);
        Assert.Null(examination.Outcome);
    }

    [Theory]
    [InlineData("the authorized synthetic continuity check passed.")]
    [InlineData("The authorized synthetic  continuity check passed.")]
    public async Task Exact_artifact_rejects_case_or_internal_whitespace_changes(string changedClaim)
    {
        var claim = Claim(changedClaim);
        var report = Report(
            claim,
            "continuity-support",
            "checks/continuity/support",
            VerificationOutcome.Supports);

        var examination = await _reader.ExamineAsync(report, claim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Rejected, examination.Status);
        Assert.Null(examination.Outcome);
    }

    [Fact]
    public async Task Unregistered_source_type_is_unavailable()
    {
        var claim = Claim("The authorized synthetic continuity check passed.");
        var report = Report(claim, "continuity-support", "checks/continuity/support", VerificationOutcome.Supports) with
        {
            Evidence = new MemoryEvidence
            {
                SourceType = "caller-invented-source",
                SourceId = "continuity-support",
                Locator = "checks/continuity/support"
            }
        };

        var examination = await _reader.ExamineAsync(report, claim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Unavailable, examination.Status);
        Assert.Null(examination.Outcome);
    }

    [Fact]
    public async Task Owner_scope_report_cannot_match_project_scoped_artifact_or_target()
    {
        var projectClaim = Claim("The authorized synthetic continuity check passed.");
        var ownerClaim = projectClaim with { Project = "owner:andreas" };
        var ownerReportForProject = Report(
            projectClaim,
            "continuity-support",
            "checks/continuity/support",
            VerificationOutcome.Supports) with
        {
            Project = "owner:andreas"
        };
        var ownerReportForOwner = Report(
            ownerClaim,
            "continuity-support",
            "checks/continuity/support",
            VerificationOutcome.Supports);

        var crossScopeExam = await _reader.ExamineAsync(ownerReportForProject, projectClaim, Now, CancellationToken.None);
        var artifactScopeMismatchExam = await _reader.ExamineAsync(ownerReportForOwner, ownerClaim, Now, CancellationToken.None);

        Assert.Equal(VerificationExaminationStatus.Rejected, crossScopeExam.Status);
        Assert.Null(crossScopeExam.Outcome);
        Assert.Equal(VerificationExaminationStatus.Rejected, artifactScopeMismatchExam.Status);
        Assert.Null(artifactScopeMismatchExam.Outcome);
    }

    private static AgentMemoryRecord Claim(string text) => new()
    {
        Id = "claim-1",
        SubmissionId = "claim-submission",
        Project = "/synthetic/trusted-verifier",
        Text = text,
        SubmittedBy = "synthetic-agent",
        SubmittedAtUtc = Now,
        Kind = AgentMemoryKind.Observation,
        Authority = MemoryAuthority.AgentObservation,
        Evidence = new MemoryEvidence
        {
            SourceType = "synthetic-session",
            SourceId = "session-1",
            Locator = "turn/1"
        },
        Lifecycle = MemoryLifecycle.Active,
        Verification = MemoryVerification.Unverified
    };

    private static AgentMemoryRecord Report(
        AgentMemoryRecord claim,
        string sourceId,
        string locator,
        VerificationOutcome outcome) => new()
        {
            Id = $"report-{sourceId}",
            SubmissionId = $"submission-{sourceId}",
            Project = claim.Project,
            Text = "Caller-reported verification result.",
            SubmittedBy = "synthetic-agent",
            SubmittedAtUtc = Now,
            Kind = AgentMemoryKind.VerificationEvidence,
            Authority = MemoryAuthority.AgentVerificationReport,
            Evidence = new MemoryEvidence
            {
                SourceType = AuthorizedSyntheticVerificationEvidenceReader.SourceType,
                SourceId = sourceId,
                Locator = locator
            },
            RelatedMemoryId = claim.Id,
            VerificationOutcome = outcome,
            Lifecycle = MemoryLifecycle.Active,
            Verification = MemoryVerification.Unverified
        };
}
