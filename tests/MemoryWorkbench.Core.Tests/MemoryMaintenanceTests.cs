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

        var reportedEvidence = plan.Transitions.Single(transition => transition.After.Id == evidence.Id);
        Assert.Equal(MemoryVerification.Unverified, reportedEvidence.After.Verification);
        Assert.Null(reportedEvidence.After.LastVerifierRunId);
        Assert.Contains("caller-reported", reportedEvidence.Reason);
        Assert.Empty(plan.Assessments);
        Assert.DoesNotContain(plan.Transitions, transition => transition.After.Id == claim.Id);
    }

    [Theory]
    [InlineData(VerificationOutcome.Supports, MemoryLifecycle.Active, MemoryVerification.Supported)]
    [InlineData(VerificationOutcome.Refutes, MemoryLifecycle.Disputed, MemoryVerification.Refuted)]
    public void Trusted_examination_changes_the_claim_and_records_a_structured_assessment(
        VerificationOutcome outcome,
        MemoryLifecycle expectedLifecycle,
        MemoryVerification expectedVerification)
    {
        var claim = Memory("trusted-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var report = VerificationReport("trusted-report", claim.Id, VerificationOutcome.Supports);
        var examination = Examination(report, outcome, VerificationExaminationStatus.Examined);

        var plan = _planner.Plan(
            Command("verifier-trusted", MaintenanceRole.Verifier, 10),
            [claim, report],
            [examination]);

        var changedClaim = plan.Transitions.Single(transition => transition.After.Id == claim.Id).After;
        Assert.Equal(expectedLifecycle, changedClaim.Lifecycle);
        Assert.Equal(expectedVerification, changedClaim.Verification);
        Assert.Equal(MemoryAuthority.AgentObservation, changedClaim.Authority);
        Assert.Equal("verifier-trusted", changedClaim.LastVerifierRunId);
        var assessment = Assert.Single(plan.Assessments);
        Assert.Equal(report.Id, assessment.ReportMemoryId);
        Assert.Equal(claim.Id, assessment.TargetMemoryId);
        Assert.Equal(outcome, assessment.Outcome);
        Assert.Equal("trusted-fixture-verifier", assessment.VerifierIdentity);
    }

    [Fact]
    public void Conflicting_trusted_examinations_preserve_contested_disagreement()
    {
        var claim = Memory("contested-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var supporting = VerificationReport("a-support", claim.Id, VerificationOutcome.Supports);
        var refuting = VerificationReport("b-refute", claim.Id, VerificationOutcome.Refutes);

        var plan = _planner.Plan(
            Command("verifier-contested", MaintenanceRole.Verifier, 10),
            [claim, supporting, refuting],
            [
                Examination(supporting, VerificationOutcome.Supports, VerificationExaminationStatus.Examined),
                Examination(refuting, VerificationOutcome.Refutes, VerificationExaminationStatus.Examined)
            ]);

        var finalClaim = plan.Transitions.Last(transition => transition.After.Id == claim.Id).After;
        Assert.Equal(MemoryLifecycle.Disputed, finalClaim.Lifecycle);
        Assert.Equal(MemoryVerification.Contested, finalClaim.Verification);
        Assert.Equal(1, plan.Run.ContestedItems);
        Assert.Equal(2, plan.Assessments.Count);
    }

    [Theory]
    [InlineData(VerificationOutcome.Supports, VerificationOutcome.Refutes)]
    [InlineData(VerificationOutcome.Refutes, VerificationOutcome.Supports)]
    public void Trusted_disagreement_across_runs_remains_contested_in_either_order(
        VerificationOutcome firstOutcome,
        VerificationOutcome secondOutcome)
    {
        var claim = Memory("cross-run-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var firstReport = VerificationReport("first-report", claim.Id, firstOutcome);
        var firstPlan = _planner.Plan(
            Command("verifier-first", MaintenanceRole.Verifier, 10),
            [claim, firstReport],
            [Examination(firstReport, firstOutcome, VerificationExaminationStatus.Examined)]);
        var firstClaim = firstPlan.Transitions.Single(transition => transition.After.Id == claim.Id).After;
        var processedFirstReport = firstPlan.Transitions.Single(transition => transition.After.Id == firstReport.Id).After;
        var secondReport = VerificationReport("second-report", claim.Id, secondOutcome);

        var secondPlan = _planner.Plan(
            Command("verifier-second", MaintenanceRole.Verifier, 10),
            [firstClaim, processedFirstReport, secondReport],
            [Examination(secondReport, secondOutcome, VerificationExaminationStatus.Examined)],
            firstPlan.Assessments);

        var finalClaim = secondPlan.Transitions.Single(transition => transition.After.Id == claim.Id).After;
        Assert.Equal(MemoryLifecycle.Disputed, finalClaim.Lifecycle);
        Assert.Equal(MemoryVerification.Contested, finalClaim.Verification);
        Assert.Equal(1, secondPlan.Run.ContestedItems);
        Assert.Single(secondPlan.Assessments);
    }

    [Fact]
    public void Two_reports_for_the_same_artifact_create_one_durable_assessment()
    {
        var claim = Memory("same-artifact-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var firstReport = VerificationReport("same-artifact-a", claim.Id, VerificationOutcome.Supports);
        var secondReport = VerificationReport("same-artifact-b", claim.Id, VerificationOutcome.Supports) with
        {
            Evidence = firstReport.Evidence
        };

        var plan = _planner.Plan(
            Command("verifier-same-artifact", MaintenanceRole.Verifier, 10),
            [claim, firstReport, secondReport],
            [
                Examination(firstReport, VerificationOutcome.Supports, VerificationExaminationStatus.Examined),
                Examination(secondReport, VerificationOutcome.Supports, VerificationExaminationStatus.Examined)
            ]);

        Assert.Single(plan.Assessments);
        Assert.Equal(
            MemoryVerification.Supported,
            plan.Transitions.Single(transition => transition.After.Id == claim.Id).After.Verification);
    }

    [Fact]
    public void Trusted_verifier_stops_at_the_explicit_budget()
    {
        var firstClaim = Memory("budget-claim-a", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var secondClaim = Memory("budget-claim-b", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var firstReport = VerificationReport("budget-report-a", firstClaim.Id, VerificationOutcome.Supports);
        var secondReport = VerificationReport("budget-report-b", secondClaim.Id, VerificationOutcome.Supports);

        var plan = _planner.Plan(
            Command("verifier-budget", MaintenanceRole.Verifier, 1),
            [firstClaim, secondClaim, firstReport, secondReport],
            [
                Examination(firstReport, VerificationOutcome.Supports, VerificationExaminationStatus.Examined),
                Examination(secondReport, VerificationOutcome.Supports, VerificationExaminationStatus.Examined)
            ]);

        Assert.True(plan.Run.BudgetExhausted);
        Assert.Equal(2, plan.Run.EligibleItems);
        Assert.Equal(1, plan.Run.ExaminedItems);
        Assert.Single(plan.Assessments);
        Assert.DoesNotContain(plan.Transitions, transition => transition.After.Id == secondReport.Id);
        Assert.DoesNotContain(plan.Transitions, transition => transition.After.Id == secondClaim.Id);
    }

    [Fact]
    public void Unavailable_trusted_source_requires_an_explicit_new_attempt_and_leaves_target_unverified()
    {
        var claim = Memory("unavailable-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var report = VerificationReport("unavailable-report", claim.Id, VerificationOutcome.Supports);

        var plan = _planner.Plan(
            Command("verifier-unavailable", MaintenanceRole.Verifier, 10),
            [claim, report],
            [Examination(report, null, VerificationExaminationStatus.Unavailable)]);

        var retainedReport = Assert.Single(plan.Transitions).After;
        Assert.Equal("verifier-unavailable", retainedReport.LastVerifierRunId);
        Assert.Equal(MemoryVerification.Unverified, retainedReport.Verification);
        Assert.Equal(MemoryVerification.Unverified, claim.Verification);
        Assert.Equal(1, plan.Run.UnavailableEvidenceItems);
        Assert.Equal(VerificationExaminationStatus.Unavailable, Assert.Single(plan.Assessments).Status);
    }

    [Fact]
    public void Explicit_attempt_can_target_a_previously_unavailable_report()
    {
        var claim = Memory("retry-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var report = VerificationReport("retry-report", claim.Id, VerificationOutcome.Supports) with
        {
            LastVerifierRunId = "verifier-unavailable-earlier"
        };
        var command = Command("verifier-explicit-retry", MaintenanceRole.Verifier, 10) with
        {
            TargetReportMemoryId = report.Id
        };

        var plan = _planner.Plan(
            command,
            [claim, report],
            [Examination(report, VerificationOutcome.Supports, VerificationExaminationStatus.Examined)]);

        Assert.Equal(
            MemoryVerification.Supported,
            plan.Transitions.Single(transition => transition.After.Id == claim.Id).After.Verification);
        Assert.Equal(
            "verifier-explicit-retry",
            plan.Transitions.Single(transition => transition.After.Id == report.Id).After.LastVerifierRunId);
    }

    [Fact]
    public void Rejected_artifact_is_terminal_for_the_report_but_never_changes_the_target()
    {
        var claim = Memory("rejected-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var report = VerificationReport("rejected-report", claim.Id, VerificationOutcome.Supports);

        var plan = _planner.Plan(
            Command("verifier-rejected", MaintenanceRole.Verifier, 10),
            [claim, report],
            [Examination(report, null, VerificationExaminationStatus.Rejected)]);

        var rejectedReport = Assert.Single(plan.Transitions).After;
        Assert.Equal("verifier-rejected", rejectedReport.LastVerifierRunId);
        Assert.Equal(MemoryVerification.NotApplicable, rejectedReport.Verification);
        Assert.Equal(MemoryVerification.Unverified, claim.Verification);
        Assert.Equal(VerificationExaminationStatus.Rejected, Assert.Single(plan.Assessments).Status);
    }

    [Fact]
    public void Explicit_attempt_cannot_reopen_a_terminal_report()
    {
        var claim = Memory("terminal-claim", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active,
            LastVerifierRunId = "verifier-earlier"
        };
        var report = VerificationReport("terminal-report", claim.Id, VerificationOutcome.Supports) with
        {
            Verification = MemoryVerification.NotApplicable,
            LastVerifierRunId = "verifier-rejected"
        };
        var command = Command("verifier-reopen", MaintenanceRole.Verifier, 10) with
        {
            TargetReportMemoryId = report.Id
        };

        var plan = _planner.Plan(command, [claim, report]);

        Assert.Empty(plan.Transitions);
        Assert.Empty(plan.Assessments);
        Assert.Equal(0, plan.Run.EligibleItems);
    }

    [Fact]
    public void Trusted_assessments_never_mutate_owner_expired_or_superseded_targets()
    {
        var owner = Memory("owner-target", AgentMemoryKind.Correction) with
        {
            Lifecycle = MemoryLifecycle.Active,
            Authority = MemoryAuthority.OwnerCorrection,
            Verification = MemoryVerification.NotApplicable
        };
        var expired = Memory("expired-target", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active,
            ValidUntilUtc = Now.AddMinutes(-1)
        };
        var superseded = Memory("superseded-target", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Superseded,
            SupersededByMemoryId = "current-target"
        };
        var ownerReport = VerificationReport("owner-report", owner.Id, VerificationOutcome.Refutes);
        var expiredReport = VerificationReport("expired-report", expired.Id, VerificationOutcome.Refutes);
        var supersededReport = VerificationReport("superseded-report", superseded.Id, VerificationOutcome.Refutes);

        var plan = _planner.Plan(
            Command("verifier-protected-targets", MaintenanceRole.Verifier, 10),
            [owner, expired, superseded, ownerReport, expiredReport, supersededReport],
            [
                Examination(ownerReport, VerificationOutcome.Refutes, VerificationExaminationStatus.Examined),
                Examination(expiredReport, VerificationOutcome.Refutes, VerificationExaminationStatus.Examined),
                Examination(supersededReport, VerificationOutcome.Refutes, VerificationExaminationStatus.Examined)
            ]);

        Assert.Equal(3, plan.Assessments.Count);
        Assert.DoesNotContain(plan.Transitions, transition =>
            transition.After.Id == owner.Id
            || transition.After.Id == expired.Id
            || transition.After.Id == superseded.Id);
    }

    [Fact]
    public void Attempt_keys_are_stable_bounded_and_whitespace_normalized()
    {
        Assert.Equal(MemoryMaintenanceAttempt.Key("attempt-1"), MemoryMaintenanceAttempt.Key("  attempt-1  "));
        Assert.Equal(64, MemoryMaintenanceAttempt.Key("attempt-1").Length);
        Assert.Throws<ArgumentException>(() =>
            MemoryMaintenanceAttempt.Key(new string('x', MemoryMaintenanceAttempt.MaximumAttemptIdLength + 1)));
    }

    [Theory]
    [InlineData(245)]
    [InlineData(246)]
    [InlineData(256)]
    public void Attempt_keys_accept_every_valid_boundary_length(int length)
    {
        Assert.Equal(64, MemoryMaintenanceAttempt.Key(new string('x', length)).Length);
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

    private static AgentMemoryRecord VerificationReport(
        string id,
        string targetId,
        VerificationOutcome outcome) => Memory(id, AgentMemoryKind.VerificationEvidence) with
        {
            Lifecycle = MemoryLifecycle.Active,
            RelatedMemoryId = targetId,
            VerificationOutcome = outcome,
            Evidence = new MemoryEvidence
            {
                SourceType = "trusted-synthetic-artifact",
                SourceId = $"artifact-{id}",
                Locator = $"checks/{id}"
            }
        };

    private static TrustedVerificationExamination Examination(
        AgentMemoryRecord report,
        VerificationOutcome? outcome,
        VerificationExaminationStatus status) => new()
        {
            ReportMemoryId = report.Id,
            TargetMemoryId = report.RelatedMemoryId!,
            Status = status,
            Outcome = outcome,
            VerifierIdentity = "trusted-fixture-verifier",
            Evidence = report.Evidence,
            ArtifactSha256 = new string('a', 64),
            TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256($"Text for {report.RelatedMemoryId}"),
            VerifierPolicyVersion = "trusted-fixture-policy/v1",
            ExaminedAtUtc = Now,
            Explanation = status == VerificationExaminationStatus.Examined
                ? "The trusted fixture was examined."
                : "The trusted fixture could not establish an outcome."
        };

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
