using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class RepositoryOutcomeReconciliationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Digest = new('a', 64);
    private readonly MemoryMaintenancePlanner _planner = new();

    [Theory]
    [InlineData(true, VerificationOutcome.Supports, VerificationOutcome.Refutes)]
    [InlineData(false, VerificationOutcome.Supports, VerificationOutcome.Refutes)]
    [InlineData(true, VerificationOutcome.Refutes, VerificationOutcome.Supports)]
    [InlineData(false, VerificationOutcome.Refutes, VerificationOutcome.Supports)]
    public void Opposing_repository_and_synthetic_verdicts_contest_in_either_order(
        bool repositoryFirst, VerificationOutcome repositoryOutcome, VerificationOutcome syntheticOutcome)
    {
        var claim = Claim();
        var first = repositoryFirst
            ? Repository(claim, 1, repositoryOutcome)
            : Synthetic(claim, 1, syntheticOutcome);
        claim = Updated(first, claim);
        var second = repositoryFirst
            ? Synthetic(claim, 2, syntheticOutcome, first.Assessments)
            : Repository(claim, 2, repositoryOutcome, first.Assessments);

        Assert.Equal(MemoryVerification.Contested, Updated(second, claim).Verification);
        Assert.Equal(MemoryLifecycle.Disputed, Updated(second, claim).Lifecycle);
        Assert.Equal(1, second.Run.ContestedItems);
    }

    [Theory]
    [InlineData(MemoryLifecycle.Active)]
    [InlineData(MemoryLifecycle.Disputed)]
    public void Later_repository_support_restores_only_a_repository_introduced_dispute(MemoryLifecycle initialLifecycle)
    {
        var claim = Claim() with { Lifecycle = initialLifecycle, LastCuratorRunId = "curator" };
        var first = Repository(claim, 1, VerificationOutcome.Refutes);
        claim = Updated(first, claim);
        Assert.Equal(MemoryLifecycle.Disputed, claim.Lifecycle);

        var unavailable = Repository(claim, 2, null, first.Assessments);
        Assert.Empty(unavailable.Transitions);
        Assert.Equal(1, unavailable.Run.UnavailableEvidenceItems);

        var prior = first.Assessments.Concat(unavailable.Assessments).ToArray();
        var supported = Repository(claim, 3, VerificationOutcome.Supports, prior);
        claim = Updated(supported, claim);
        Assert.Equal(MemoryVerification.Supported, claim.Verification);
        Assert.Equal(initialLifecycle, claim.Lifecycle);

        var history = prior.Concat(supported.Assessments).Reverse().ToArray();
        var synthetic = Synthetic(claim, 4, VerificationOutcome.Supports, history);
        Assert.Equal(MemoryVerification.Supported, Updated(synthetic, claim).Verification);
        Assert.Equal(initialLifecycle, Updated(synthetic, claim).Lifecycle);
    }

    [Fact]
    public void Unavailable_snapshot_leaves_the_previous_verdict_applicable_to_synthetic_evidence()
    {
        var claim = Claim();
        var refutation = Repository(claim, 1, VerificationOutcome.Refutes);
        claim = Updated(refutation, claim);
        var unavailable = Repository(claim, 2, null, refutation.Assessments);
        var synthetic = Synthetic(claim, 3, VerificationOutcome.Supports,
            [.. refutation.Assessments, .. unavailable.Assessments]);

        Assert.Equal(MemoryVerification.Contested, Updated(synthetic, claim).Verification);
        var supported = Repository(Updated(synthetic, claim), 4, VerificationOutcome.Supports,
            [.. refutation.Assessments, .. unavailable.Assessments, .. synthetic.Assessments]);
        Assert.Equal(MemoryVerification.Supported, Updated(supported, claim).Verification);
        Assert.Equal(MemoryLifecycle.Active, Updated(supported, claim).Lifecycle);
    }

    [Fact]
    public void Late_arriving_older_snapshot_cannot_supersede_a_newer_verdict()
    {
        var claim = Claim();
        var support = Repository(claim, 2, VerificationOutcome.Supports);
        claim = Updated(support, claim);

        var late = Repository(claim, 1, VerificationOutcome.Refutes, support.Assessments);
        Assert.Empty(late.Transitions);
        Assert.Single(late.Assessments);

        var synthetic = Synthetic(claim, 3, VerificationOutcome.Supports, [.. support.Assessments, .. late.Assessments]);
        Assert.Equal(MemoryVerification.Supported, Updated(synthetic, claim).Verification);
    }

    [Fact]
    public void Later_repository_support_preserves_a_dispute_recorded_by_the_curator()
    {
        var claim = Claim();
        var refutation = Repository(claim, 1, VerificationOutcome.Refutes);
        claim = Updated(refutation, claim) with { LastCuratorRunId = "later-curator" };

        var support = Repository(claim, 2, VerificationOutcome.Supports, refutation.Assessments);
        Assert.Equal(MemoryVerification.Supported, Updated(support, claim).Verification);
        Assert.Equal(MemoryLifecycle.Disputed, Updated(support, claim).Lifecycle);
    }

    [Fact]
    public void Repository_replays_are_idempotent_and_owner_or_changed_snapshots_cannot_be_applied()
    {
        var claim = Claim();
        var first = Repository(claim, 1, VerificationOutcome.Supports);
        var replay = Repository(Updated(first, claim), 1, VerificationOutcome.Supports, first.Assessments, snapshot: claim);
        Assert.Empty(replay.Transitions);
        Assert.Empty(replay.Assessments);

        var owner = claim with { Authority = MemoryAuthority.OwnerCorrection };
        Assert.Empty(Repository(owner, 2, VerificationOutcome.Refutes, snapshot: claim).Transitions);
        Assert.Empty(Repository(owner, 2, VerificationOutcome.Refutes).Assessments);

        var changed = claim with { LastVerifierRunId = "concurrent-verifier" };
        var outdated = Repository(changed, 2, VerificationOutcome.Refutes, snapshot: claim);
        Assert.Empty(outdated.Transitions);
        Assert.Equal(VerificationExaminationStatus.Rejected, Assert.Single(outdated.Assessments).Status);
    }

    [Fact]
    public void Hash_without_a_line_anchor_cannot_change_or_reconcile_a_verdict()
    {
        var claim = Claim();
        var unanchored = Repository(claim, 1, VerificationOutcome.Refutes, locator: "src/claim.cs");
        Assert.Empty(unanchored.Transitions);
        var assessment = Assert.Single(unanchored.Assessments);
        Assert.Equal(VerificationExaminationStatus.Rejected, assessment.Status);
        Assert.Null(assessment.Outcome);

        var synthetic = Synthetic(claim, 2, VerificationOutcome.Supports,
            [assessment with { Status = VerificationExaminationStatus.Examined, Outcome = VerificationOutcome.Refutes }]);
        Assert.Equal(MemoryVerification.Supported, Updated(synthetic, claim).Verification);
    }

    [Fact]
    public void Stale_repository_claim_is_counted_once_and_cannot_be_revived_by_either_verifier()
    {
        var claim = Claim();
        var synthetic = Synthetic(claim, 1, VerificationOutcome.Supports);
        claim = Updated(synthetic, claim);
        var stale = Repository(claim, 2, VerificationOutcome.Stale, synthetic.Assessments, locator: "src/claim.cs");
        claim = Updated(stale, claim);
        Assert.Equal(MemoryLifecycle.Stale, claim.Lifecycle);
        Assert.Equal(MemoryVerification.Unverified, claim.Verification);
        Assert.Equal(1, stale.Run.StaleItems);
        Assert.Equal(0, stale.Run.UnsupportedItems);

        Assert.Empty(Repository(claim, 3, VerificationOutcome.Supports, stale.Assessments).Transitions);
        Assert.DoesNotContain(Synthetic(claim, 3, VerificationOutcome.Supports, stale.Assessments).Transitions,
            transition => transition.After.Id == claim.Id);
    }

    [Fact]
    public void Historical_verdict_for_different_claim_content_is_inapplicable()
    {
        var claim = Claim();
        var previous = Repository(claim, 1, VerificationOutcome.Refutes);
        claim = claim with { Text = "A revised claim." };

        var synthetic = Synthetic(claim, 2, VerificationOutcome.Supports, previous.Assessments);
        Assert.Equal(MemoryVerification.Supported, Updated(synthetic, claim).Verification);
    }

    private MemoryMaintenancePlan Repository(
        AgentMemoryRecord claim, int run, VerificationOutcome? outcome,
        IReadOnlyList<MemoryVerificationAssessment>? history = null,
        string locator = "src/claim.cs#L1-L2", AgentMemoryRecord? snapshot = null)
    {
        snapshot ??= claim;
        var command = Command(run) with { VerifyScope = true, VerificationCandidates = [snapshot] };
        var anchor = new MemoryEvidence
        {
            SourceType = "git", SourceId = run.ToString("x40"), Locator = locator, Sha256 = Digest
        };
        return _planner.Plan(command, [claim],
            [Examination(snapshot, snapshot.Id, anchor, command, outcome)], history);
    }

    private MemoryMaintenancePlan Synthetic(
        AgentMemoryRecord claim, int run, VerificationOutcome outcome,
        IReadOnlyList<MemoryVerificationAssessment>? history = null)
    {
        var command = Command(run);
        var report = Claim() with
        {
            Id = $"report-{run}",
            Kind = AgentMemoryKind.VerificationEvidence,
            RelatedMemoryId = claim.Id,
            VerificationOutcome = outcome,
            Evidence = new MemoryEvidence { SourceType = "fixture", SourceId = "test", Locator = $"report-{run}" }
        };
        return _planner.Plan(command, [claim, report],
            [Examination(claim, report.Id, report.Evidence, command, outcome)], history);
    }

    private static AgentMemoryRecord Updated(MemoryMaintenancePlan plan, AgentMemoryRecord claim) =>
        Assert.Single(plan.Transitions, transition => transition.After.Id == claim.Id).After;

    private static MemoryMaintenanceCommand Command(int run) =>
        new($"run-{run}", "test/project", MaintenanceRole.Verifier, 10, Now.AddMinutes(run));

    private static TrustedVerificationExamination Examination(
        AgentMemoryRecord claim, string reportId, MemoryEvidence evidence, MemoryMaintenanceCommand command,
        VerificationOutcome? outcome) => new()
        {
            ReportMemoryId = reportId,
            TargetMemoryId = claim.Id,
            Status = outcome.HasValue ? VerificationExaminationStatus.Examined : VerificationExaminationStatus.Unavailable,
            Outcome = outcome,
            Evidence = evidence,
            ArtifactSha256 = Digest,
            TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256(claim.Text),
            ExaminedAtUtc = command.StartedAtUtc,
            VerifierIdentity = "test-verifier",
            VerifierPolicyVersion = "test-policy",
            Explanation = "Examined fixture evidence."
        };

    private static AgentMemoryRecord Claim() => new()
    {
        Id = "claim",
        SubmissionId = "submission",
        Project = "test/project",
        Text = "The claim appears in source.",
        SubmittedBy = "test",
        SubmittedAtUtc = Now,
        Kind = AgentMemoryKind.Observation,
        Authority = MemoryAuthority.AgentObservation,
        Evidence = new MemoryEvidence { SourceType = "git", SourceId = new string('b', 40), Locator = "src/claim.cs#L1" },
        Lifecycle = MemoryLifecycle.Active,
        Verification = MemoryVerification.Unverified
    };
}
