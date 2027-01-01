using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class MemoryScopeManagementTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T08:00:00Z");

    [Theory]
    [InlineData(" Team", "Other", "reason")]
    [InlineData("Team", "Other ", "reason")]
    [InlineData("Team", "Team", "reason")]
    [InlineData("Team", "OWNER:Ada", "reason")]
    [InlineData("Team", "owner:a/b", "reason")]
    [InlineData("Team", "personal:Ada", "reason")]
    [InlineData("Team", "A\nB", "reason")]
    [InlineData("Team", "Other", "   ")]
    public void Move_requires_valid_exact_distinct_scopes_and_a_reason(string source, string target, string reason) =>
        Assert.Throws<ArgumentException>(() => MemoryScopeChange.Move(source, null, target, null, reason));

    [Fact]
    public void Declared_scope_kind_must_match_and_case_distinguishes_project_keys()
    {
        Assert.Throws<ArgumentException>(() => MemoryScopeChange.Move("Team", null, "owner:Ada", MemoryScopeKind.Project, "reason"));
        Assert.Throws<ArgumentException>(() => MemoryScopeChange.Retire("Team", null, new string('a', 1001)));
        var change = MemoryScopeChange.Move("Team", MemoryScopeKind.Project, "team", MemoryScopeKind.Project, " reason ");
        Assert.Equal("team", change.TargetScope!.Key);
        Assert.Equal("reason", change.Reason);
    }

    [Fact]
    public void Move_preserves_provenance_and_expiry_and_starts_fresh_for_scoped_verification()
    {
        var source = Observation() with
        {
            Verification = MemoryVerification.Supported,
            RelatedMemoryId = "local-reference",
            LastCuratorRunId = "curator",
            LastVerifierRunId = "verifier"
        };
        var change = MemoryScopeChange.Move(source.Project, MemoryScopeKind.Project, "owner:Ada", MemoryScopeKind.Owner, "Scope corrected.");
        Assert.True(change.CanApply(source, Now));
        var moved = change.CreateTarget(source, "destination");
        Assert.Equal(source with
        {
            Id = "destination",
            Project = "owner:Ada",
            Verification = MemoryVerification.Unverified,
            RelatedMemoryId = null,
            LastCuratorRunId = null,
            LastVerifierRunId = null
        }, moved);
        Assert.True(change.IsExactTarget(source, moved, Now));
        var keyed = source with { FactKey = "workstation.os" };
        var destination = change.CreateTarget(keyed, "keyed");
        Assert.Equal(keyed.FactKey, destination.FactKey);
        Assert.False(change.IsExactTarget(keyed, destination with { FactKey = "garden" }, Now));
        Assert.False(change.IsExactTarget(source, moved with { Project = "owner:ada" }, Now));
        Assert.False(change.IsExactTarget(source, moved with { Text = moved.Text.ToUpperInvariant() }, Now));
        Assert.False(change.IsExactTarget(source, moved with { Evidence = moved.Evidence with { Locator = "other" } }, Now));
        Assert.False(change.IsExactTarget(source, moved with { Lifecycle = MemoryLifecycle.Disputed }, Now));
    }

    [Fact]
    public void Retired_observations_stay_out_of_context_and_agent_corrections_cannot_replace_them()
    {
        var source = Observation();
        var move = MemoryScopeChange.Move(source.Project, null, "Other", null, "Scope corrected.");
        var retire = MemoryScopeChange.Retire(source.Project, null, "Obsolete.");
        var expired = source with { ValidUntilUtc = Now };
        var retired = expired with { Lifecycle = MemoryLifecycle.Excluded };
        Assert.False(move.CanApply(expired, Now));
        Assert.False(move.CanApply(source with { Lifecycle = MemoryLifecycle.Disputed }, Now));
        Assert.True(retire.CanApply(expired, Now));
        Assert.True(retire.CanApply(source with { Lifecycle = MemoryLifecycle.Pending }, Now));
        Assert.False(retire.CanApply(retired, Now));
        Assert.False(retire.CanApply(source with { Kind = AgentMemoryKind.ReportedOutcome }, Now));
        var context = new ProjectContextComposer().Compose(source.Project, [], [retired]);
        Assert.True(context.Abstained);
        Assert.Empty(context.StaleMemories);

        var correction = source with
        {
            Id = "correction",
            Kind = AgentMemoryKind.Correction,
            Authority = MemoryAuthority.AgentCorrection,
            Lifecycle = MemoryLifecycle.Pending,
            RelatedMemoryId = retired.Id
        };
        var plan = new MemoryMaintenancePlanner().Plan(
            new MemoryMaintenanceCommand("late-correction", source.Project, MaintenanceRole.Curator, 10, Now),
            [retired, correction]);
        Assert.Equal(MemoryLifecycle.Disputed, Assert.Single(plan.Transitions).After.Lifecycle);
    }

    private static AgentMemoryRecord Observation() => AgentMemoryFactory.Create(new AgentMemorySubmission
    {
        SubmissionId = "observation",
        Project = "Team/Project",
        Text = "Deployment uses a local database.",
        SubmittedBy = "agent",
        Kind = AgentMemoryKind.Observation,
        Uncertainty = "From test run only.",
        Evidence = new MemoryEvidence { SourceType = "test", SourceId = "run-1", Locator = "turn/4", Sha256 = "example" },
        ValidUntilUtc = Now.AddDays(1)
    }, Now.AddDays(-1)) with
    { Lifecycle = MemoryLifecycle.Active };
}
