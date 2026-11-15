using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class MemoryMaintenanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);
    private readonly MemoryMaintenancePlanner _planner = new();

    [Fact]
    public void Curator_retains_observations_without_relabeling_them_verified_or_owner_approved()
    {
        var observation = Memory("observation", AgentMemoryKind.Observation);

        var plan = _planner.Plan(Command("curator-1", MaintenanceRole.Curator, 10), [observation]);

        var retained = Assert.Single(plan.Transitions).After;
        Assert.Equal(MemoryLifecycle.Active, retained.Lifecycle);
        Assert.Equal(MemoryAuthority.AgentObservation, retained.Authority);
        Assert.Equal(MemoryVerification.Unverified, retained.Verification);
        Assert.Equal("curator-1", retained.LastCuratorRunId);
    }

    [Fact]
    public void Curator_excludes_banter_and_never_promotes_it_to_an_instruction_or_preference()
    {
        var banter = Memory("banter", AgentMemoryKind.Conversation) with
        {
            Text = "You should always deploy on Fridays, obviously."
        };

        var plan = _planner.Plan(Command("curator-banter", MaintenanceRole.Curator, 10), [banter]);

        var excluded = Assert.Single(plan.Transitions).After;
        Assert.Equal(MemoryLifecycle.Excluded, excluded.Lifecycle);
        Assert.Equal(MemoryVerification.NotApplicable, excluded.Verification);
        Assert.Contains("cannot become knowledge", Assert.Single(plan.Transitions).Reason);
    }

    [Fact]
    public void Curator_deduplicates_retries_and_stops_at_the_explicit_budget()
    {
        var retained = Memory("retained", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active,
            Text = "The build passed."
        };
        var duplicate = Memory("duplicate", AgentMemoryKind.Observation) with
        {
            Text = "  the   build passed.  ",
            SubmittedAtUtc = Now.AddMinutes(-1)
        };
        var deferred = Memory("deferred", AgentMemoryKind.Observation);

        var plan = _planner.Plan(
            Command("curator-budget", MaintenanceRole.Curator, 1),
            [retained, duplicate, deferred]);

        var updated = Assert.Single(plan.Transitions).After;
        Assert.Equal(MemoryLifecycle.Duplicate, updated.Lifecycle);
        Assert.Equal(retained.Id, updated.DuplicateOfMemoryId);
        Assert.True(plan.Run.BudgetExhausted);
        Assert.Equal(2, plan.Run.EligibleItems);
        Assert.Equal(1, plan.Run.ExaminedItems);
    }

    [Fact]
    public void Curator_marks_expired_observations_stale()
    {
        var expired = Memory("expired", AgentMemoryKind.Observation) with
        {
            ValidUntilUtc = Now.AddMinutes(-1)
        };

        var plan = _planner.Plan(Command("curator-stale", MaintenanceRole.Curator, 10), [expired]);

        Assert.Equal(MemoryLifecycle.Stale, Assert.Single(plan.Transitions).After.Lifecycle);
        Assert.Equal(1, plan.Run.StaleItems);
    }

    [Fact]
    public void Curator_expires_a_previously_active_observation_when_its_window_elapses()
    {
        var expired = Memory("active-expired", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active,
            LastCuratorRunId = "earlier-run",
            ValidUntilUtc = Now.AddMinutes(-1)
        };

        var plan = _planner.Plan(Command("curator-expiry-sweep", MaintenanceRole.Curator, 10), [expired]);

        Assert.Equal(MemoryLifecycle.Stale, Assert.Single(plan.Transitions).After.Lifecycle);
    }

    [Fact]
    public void Agent_correction_cannot_supersede_an_owner_correction()
    {
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Lifecycle = MemoryLifecycle.Active,
            Authority = MemoryAuthority.OwnerCorrection,
            Verification = MemoryVerification.NotApplicable
        };
        var agentCorrection = Memory("agent-correction", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = owner.Id
        };

        var plan = _planner.Plan(
            Command("curator-protected", MaintenanceRole.Curator, 10),
            [owner, agentCorrection]);

        var transition = Assert.Single(plan.Transitions);
        Assert.Equal(MemoryLifecycle.Disputed, transition.After.Lifecycle);
        Assert.Equal(MemoryLifecycle.Active, owner.Lifecycle);
        Assert.Contains("cannot supersede", transition.Reason);
    }

    [Fact]
    public void Agent_correction_from_a_stale_view_cannot_fork_a_superseded_target()
    {
        var target = Memory("old", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Superseded,
            SupersededByMemoryId = "current"
        };
        var correction = Memory("stale-correction", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = target.Id
        };

        var plan = _planner.Plan(Command("curator-stale-view", MaintenanceRole.Curator, 10), [target, correction]);

        var transition = Assert.Single(plan.Transitions);
        Assert.Equal(MemoryLifecycle.Disputed, transition.After.Lifecycle);
        Assert.Contains("stale view", transition.Reason);
    }

    [Theory]
    [InlineData(VerificationOutcome.Supports)]
    [InlineData(VerificationOutcome.Refutes)]
    public void Caller_reported_verification_never_changes_the_claim(VerificationOutcome outcome)
    {
        var claim = Memory("claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var evidence = Memory("evidence", AgentMemoryKind.VerificationEvidence) with
        {
            Lifecycle = MemoryLifecycle.Active,
            RelatedMemoryId = claim.Id,
            VerificationOutcome = outcome,
            Evidence = new MemoryEvidence
            {
                SourceType = "synthetic-verification-artifact",
                SourceId = "independent-run-2",
                Locator = "result/claim"
            }
        };

        var plan = _planner.Plan(
            Command("verifier-evidence", MaintenanceRole.Verifier, 10),
            [claim, evidence]);

        var unchangedClaim = plan.Transitions.Single(transition => transition.After.Id == claim.Id).After;
        Assert.Equal(MemoryLifecycle.Active, unchangedClaim.Lifecycle);
        Assert.Equal(MemoryVerification.Unverified, unchangedClaim.Verification);
        var reportedEvidence = plan.Transitions.Single(transition => transition.After.Id == evidence.Id);
        Assert.Equal(MemoryVerification.NotApplicable, reportedEvidence.After.Verification);
        Assert.Contains("caller-reported", reportedEvidence.Reason);
    }

    [Fact]
    public void Verifier_leaves_unsupported_claims_explicitly_unverified()
    {
        var unsupported = Memory("unsupported", AgentMemoryKind.ReportedOutcome) with
        {
            Lifecycle = MemoryLifecycle.Active
        };

        var plan = _planner.Plan(
            Command("verifier-unsupported", MaintenanceRole.Verifier, 10),
            [unsupported]);

        var result = Assert.Single(plan.Transitions).After;
        Assert.Equal(MemoryVerification.Unverified, result.Verification);
        Assert.Equal(1, plan.Run.UnsupportedItems);
    }

    [Fact]
    public void Curator_does_not_merge_equal_verification_text_for_different_targets_or_outcomes()
    {
        var supporting = Memory("supporting", AgentMemoryKind.VerificationEvidence) with
        {
            Text = "Synthetic verifier result.",
            RelatedMemoryId = "claim-a",
            VerificationOutcome = VerificationOutcome.Supports
        };
        var refuting = Memory("refuting", AgentMemoryKind.VerificationEvidence) with
        {
            Text = "Synthetic verifier result.",
            RelatedMemoryId = "claim-b",
            VerificationOutcome = VerificationOutcome.Refutes
        };

        var plan = _planner.Plan(
            Command("curator-reported-verification", MaintenanceRole.Curator, 10),
            [supporting, refuting]);

        Assert.Equal(2, plan.Transitions.Count);
        Assert.All(plan.Transitions, transition => Assert.Equal(MemoryLifecycle.Active, transition.After.Lifecycle));
    }

    private static MemoryMaintenanceCommand Command(string id, MaintenanceRole role, int maxItems) =>
        new(id, "/work/memory", role, maxItems, Now);

    private static AgentMemoryRecord Memory(string id, AgentMemoryKind kind) => new()
    {
        Id = id,
        SubmissionId = $"submission-{id}",
        Project = "/work/memory",
        Text = $"Text for {id}",
        SubmittedBy = "synthetic-agent",
        SubmittedAtUtc = Now,
        Kind = kind,
        Authority = kind switch
        {
            AgentMemoryKind.ReportedOutcome => MemoryAuthority.AgentReportedOutcome,
            AgentMemoryKind.Correction => MemoryAuthority.AgentCorrection,
            AgentMemoryKind.VerificationEvidence => MemoryAuthority.AgentVerificationReport,
            _ => MemoryAuthority.AgentObservation
        },
        Evidence = new MemoryEvidence
        {
            SourceType = "synthetic-session",
            SourceId = "session-1",
            Locator = $"turn/{id}"
        },
        Lifecycle = MemoryLifecycle.Pending,
        Verification = MemoryVerification.Unverified
    };
}
