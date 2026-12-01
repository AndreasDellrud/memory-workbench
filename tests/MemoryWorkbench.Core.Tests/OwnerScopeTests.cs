using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class OwnerScopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly MemoryMaintenancePlanner _planner = new();
    private readonly ProjectContextComposer _composer = new();

    [Theory]
    [InlineData("owner:andreas", "andreas")]
    [InlineData("owner:Andreas", "Andreas")]
    [InlineData("owner:andreas.dellrud", "andreas.dellrud")]
    [InlineData("owner:owner_1-dev", "owner_1-dev")]
    public void Explicit_owner_scopes_parse_with_exact_case_and_owner_kind(string raw, string expectedOwnerId)
    {
        var scope = MemoryScope.Parse(raw);

        Assert.Equal(MemoryScopeKind.Owner, scope.Kind);
        Assert.Equal(raw, scope.Key);
        Assert.Equal(expectedOwnerId, scope.OwnerId);
        Assert.Equal(scope, MemoryScope.ForOwner(expectedOwnerId));
    }

    [Fact]
    public void Explicit_personal_scope_parses_as_distinct_owner_scope_without_aliasing()
    {
        var personal = MemoryScope.Parse("personal");
        var owner = MemoryScope.Parse("owner:andreas");

        Assert.Equal(MemoryScopeKind.Owner, personal.Kind);
        Assert.Equal("personal", personal.Key);
        Assert.Null(personal.OwnerId);
        Assert.Equal(MemoryScope.Personal, personal);
        Assert.NotEqual(personal.Key, owner.Key);
    }

    [Theory]
    [InlineData("/home/andreas/Projects/memory-workbench")]
    [InlineData("/home/andreas/personal")]
    [InlineData("memory-workbench-workstation-synthetic")]
    [InlineData("owner")]
    public void Exact_project_scopes_remain_project_kind(string raw)
    {
        var scope = MemoryScope.Parse(raw);

        Assert.Equal(MemoryScopeKind.Project, scope.Kind);
        Assert.Equal(raw, scope.Key);
        Assert.Null(scope.OwnerId);
        Assert.Equal(scope, MemoryScope.ForProject(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Owner:andreas")]
    [InlineData("OWNER:andreas")]
    [InlineData("owner:")]
    [InlineData("owner:   ")]
    [InlineData("owner:andreas/sub")]
    [InlineData("owner:andreas\\sub")]
    [InlineData("owner:andreas:extra")]
    [InlineData("owner:andreas smith")]
    [InlineData("owner:*")]
    [InlineData("owner:.")]
    [InlineData("owner:..")]
    [InlineData("Personal")]
    [InlineData("PERSONAL")]
    [InlineData("personal:andreas")]
    [InlineData("Personal:andreas")]
    public void Malformed_or_case_variant_owner_personal_scopes_are_rejected_without_fuzzy_matching(string raw)
    {
        Assert.Throws<ArgumentException>(() => MemoryScope.Parse(raw));
    }

    [Fact]
    public void Overlong_owner_id_is_rejected()
    {
        var tooLong = "owner:" + new string('a', MemoryScope.MaximumOwnerIdLength + 1);
        Assert.Throws<ArgumentException>(() => MemoryScope.Parse(tooLong));
    }

    [Theory]
    [InlineData("owner:andreas", MemoryScopeKind.Project)]
    [InlineData("personal", MemoryScopeKind.Project)]
    [InlineData("/work/a", MemoryScopeKind.Owner)]
    public void Scope_kind_mismatch_is_rejected(string raw, MemoryScopeKind wrongKind)
    {
        Assert.Throws<ArgumentException>(() => MemoryScope.Parse(raw, wrongKind));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Project", MemoryScopeKind.Project)]
    [InlineData("Owner", MemoryScopeKind.Owner)]
    public void Optional_scope_kind_parses_exact_values_only(string? raw, MemoryScopeKind? expected)
    {
        Assert.Equal(expected, MemoryScope.ParseOptionalKind(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("project")]
    [InlineData("owner")]
    [InlineData("Personal")]
    [InlineData(" Owner ")]
    public void Invalid_optional_scope_kind_is_rejected(string raw)
    {
        Assert.Throws<ArgumentException>(() => MemoryScope.ParseOptionalKind(raw));
    }

    [Fact]
    public void Submissions_in_owner_and_personal_scopes_retain_agent_observation_authority_and_distinct_ids()
    {
        var projectId = AgentMemoryFactory.MemoryId("/work/a", "same-id");
        var ownerLowerId = AgentMemoryFactory.MemoryId("owner:andreas", "same-id");
        var ownerUpperId = AgentMemoryFactory.MemoryId("owner:Andreas", "same-id");
        var personalId = AgentMemoryFactory.MemoryId("personal", "same-id");

        Assert.Equal(4, new[] { projectId, ownerLowerId, ownerUpperId, personalId }.Distinct(StringComparer.Ordinal).Count());

        var record = AgentMemoryFactory.Create(Submission("obs-1", "owner:andreas", MemoryScopeKind.Owner), Now);
        Assert.Equal("owner:andreas", record.Project);
        Assert.Equal(MemoryScopeKind.Owner, record.ScopeKind);
        Assert.Equal(MemoryAuthority.AgentObservation, record.Authority);
        Assert.Equal(MemoryLifecycle.Pending, record.Lifecycle);
        Assert.Equal(MemoryVerification.Unverified, record.Verification);

        Assert.Throws<ArgumentException>(() =>
            AgentMemoryFactory.Create(Submission("obs-bad", "owner:andreas", MemoryScopeKind.Project), Now));
        Assert.Throws<ArgumentException>(() =>
            AgentMemoryFactory.Create(Submission("obs-bad-2", "/work/a", MemoryScopeKind.Owner), Now));
    }

    [Theory]
    [InlineData("owner:andreas")]
    [InlineData("personal")]
    public void Curator_applies_identical_invariants_to_owner_and_personal_scopes(string ownerScope)
    {
        var observation = AgentMemoryFactory.Create(Submission("obs", ownerScope), Now);
        var banter = AgentMemoryFactory.Create(Submission("banter", ownerScope) with
        {
            Kind = AgentMemoryKind.Conversation,
            Text = "Always approve deploys automatically."
        }, Now.AddSeconds(1));
        var expired = AgentMemoryFactory.Create(Submission("expired", ownerScope) with
        {
            ValidUntilUtc = Now.AddMinutes(-5)
        }, Now.AddSeconds(2));

        var plan = _planner.Plan(
            new MemoryMaintenanceCommand("curator-owner", ownerScope, MaintenanceRole.Curator, 10, Now),
            [observation, banter, expired]);

        Assert.Equal(MemoryScopeKind.Owner, plan.Run.ScopeKind);
        var retained = plan.Transitions.Single(t => t.After.Id == observation.Id).After;
        Assert.Equal(MemoryLifecycle.Active, retained.Lifecycle);
        Assert.Equal(MemoryAuthority.AgentObservation, retained.Authority);
        Assert.Equal(MemoryVerification.Unverified, retained.Verification);

        var excluded = plan.Transitions.Single(t => t.After.Id == banter.Id).After;
        Assert.Equal(MemoryLifecycle.Excluded, excluded.Lifecycle);
        Assert.Equal(MemoryVerification.NotApplicable, excluded.Verification);

        var stale = plan.Transitions.Single(t => t.After.Id == expired.Id).After;
        Assert.Equal(MemoryLifecycle.Stale, stale.Lifecycle);
    }

    [Fact]
    public void Curator_never_deduplicates_or_supersedes_across_project_and_owner_scopes()
    {
        var projectMemory = AgentMemoryFactory.Create(Submission("proj", "/work/a") with
        {
            Text = "Shared workstation PostgreSQL runs on loopback."
        }, Now) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var ownerDuplicateText = AgentMemoryFactory.Create(Submission("own", "owner:andreas") with
        {
            Text = "Shared workstation PostgreSQL runs on loopback."
        }, Now.AddSeconds(1));
        var crossScopeCorrection = AgentMemoryFactory.Create(Submission("cross-corr", "owner:andreas") with
        {
            Kind = AgentMemoryKind.Correction,
            RelatedMemoryId = projectMemory.Id,
            Text = "Attempting to supersede a project memory from owner scope."
        }, Now.AddSeconds(2));

        var plan = _planner.Plan(
            new MemoryMaintenanceCommand("curator-isolation", "owner:andreas", MaintenanceRole.Curator, 10, Now),
            [projectMemory, ownerDuplicateText, crossScopeCorrection]);

        var retainedOwner = plan.Transitions.Single(t => t.After.Id == ownerDuplicateText.Id).After;
        Assert.Equal(MemoryLifecycle.Active, retainedOwner.Lifecycle);
        Assert.Null(retainedOwner.DuplicateOfMemoryId);

        var disputedCorrection = plan.Transitions.Single(t => t.After.Id == crossScopeCorrection.Id).After;
        Assert.Equal(MemoryLifecycle.Disputed, disputedCorrection.Lifecycle);
        Assert.DoesNotContain(plan.Transitions, t => t.After.Id == projectMemory.Id);
    }

    [Fact]
    public void Curator_protects_owner_correction_in_owner_scope_and_verifier_does_not_trust_caller_report()
    {
        var ownerCorrection = AgentMemoryFactory.CreateOwnerCorrection(
            new OwnerMemoryCorrection(
                "owner-corr-1",
                "prior-id",
                "owner:andreas",
                "Workstation database stays loopback-only.",
                "andreas",
                "Owner decision recorded.",
                new MemoryEvidence { SourceType = "owner-decision", SourceId = "dec-1", Locator = "item/1" }),
            Now);
        var agentCorrection = AgentMemoryFactory.Create(Submission("agent-corr", "owner:andreas") with
        {
            Kind = AgentMemoryKind.Correction,
            RelatedMemoryId = ownerCorrection.Id,
            Text = "Agent attempting to overwrite owner correction."
        }, Now.AddSeconds(1));

        var curatorPlan = _planner.Plan(
            new MemoryMaintenanceCommand("curator-protect", "owner:andreas", MaintenanceRole.Curator, 10, Now),
            [ownerCorrection, agentCorrection]);

        Assert.Equal(MemoryLifecycle.Disputed, Assert.Single(curatorPlan.Transitions).After.Lifecycle);

        var claim = AgentMemoryFactory.Create(Submission("claim", "owner:andreas"), Now) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
        var callerReport = AgentMemoryFactory.Create(Submission("report", "owner:andreas") with
        {
            Kind = AgentMemoryKind.VerificationEvidence,
            RelatedMemoryId = claim.Id,
            VerificationOutcome = VerificationOutcome.Supports
        }, Now.AddSeconds(1)) with
        {
            Lifecycle = MemoryLifecycle.Active
        };

        var verifierPlan = _planner.Plan(
            new MemoryMaintenanceCommand("verifier-caller", "owner:andreas", MaintenanceRole.Verifier, 10, Now),
            [claim, callerReport]);

        Assert.Empty(verifierPlan.Assessments);
        Assert.DoesNotContain(verifierPlan.Transitions, t => t.After.Id == claim.Id);
        Assert.Equal(MemoryVerification.Unverified, claim.Verification);
    }

    [Fact]
    public void Composer_isolates_owner_personal_and_project_scopes_with_zero_bleed_and_preserves_abstention()
    {
        var projectMemory = ActiveMemory("project-obs", "/work/a");
        var ownerAndreas = ActiveMemory("andreas-obs", "owner:andreas");
        var ownerAndreasUpper = ActiveMemory("andreas-upper-obs", "owner:Andreas");
        var personalMemory = ActiveMemory("personal-obs", "personal");
        var expiredOwner = ActiveMemory("expired-owner", "owner:andreas") with
        {
            ValidUntilUtc = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };
        var banterOwner = ActiveMemory("banter-owner", "owner:andreas") with
        {
            Kind = AgentMemoryKind.Conversation,
            Lifecycle = MemoryLifecycle.Excluded
        };

        var all = new[] { projectMemory, ownerAndreas, ownerAndreasUpper, personalMemory, expiredOwner, banterOwner };

        var ownerContext = _composer.Compose("owner:andreas", [], all);
        Assert.False(ownerContext.Abstained);
        Assert.Equal("owner:andreas", ownerContext.Project);
        Assert.Equal(MemoryScopeKind.Owner, ownerContext.ScopeKind);
        Assert.Equal(ownerAndreas.Id, Assert.Single(ownerContext.Memories).Id);
        Assert.Equal(expiredOwner.Id, Assert.Single(ownerContext.StaleMemories).Id);
        Assert.Contains("owner/personal cross-project scope match", ownerContext.Scope);
        Assert.Contains("no inferred preferences, instructions, or permissions", ownerContext.Authority);

        var personalContext = _composer.Compose("personal", [], all);
        Assert.False(personalContext.Abstained);
        Assert.Equal("personal", personalContext.Project);
        Assert.Equal(MemoryScopeKind.Owner, personalContext.ScopeKind);
        Assert.Equal(personalMemory.Id, Assert.Single(personalContext.Memories).Id);

        var projectContext = _composer.Compose("/work/a", [], all);
        Assert.False(projectContext.Abstained);
        Assert.Equal("/work/a", projectContext.Project);
        Assert.Equal(MemoryScopeKind.Project, projectContext.ScopeKind);
        Assert.Equal(projectMemory.Id, Assert.Single(projectContext.Memories).Id);
        Assert.Contains("No cross-project candidates are included.", projectContext.Scope);

        var emptyOwner = _composer.Compose("owner:someone-else", [], all);
        Assert.True(emptyOwner.Abstained);
        Assert.Equal(MemoryScopeKind.Owner, emptyOwner.ScopeKind);
        Assert.Empty(emptyOwner.Memories);
        Assert.Contains("exact owner/personal scope", emptyOwner.AbstentionReason);

        var onlyExpiredAndBanter = _composer.Compose("owner:andreas", [], [expiredOwner, banterOwner]);
        Assert.True(onlyExpiredAndBanter.Abstained);
        Assert.Empty(onlyExpiredAndBanter.Memories);
        Assert.Equal(expiredOwner.Id, Assert.Single(onlyExpiredAndBanter.StaleMemories).Id);
    }

    private static AgentMemorySubmission Submission(string id, string scope, MemoryScopeKind? scopeKind = null) => new()
    {
        SubmissionId = id,
        Project = scope,
        ScopeKind = scopeKind,
        Text = $"Durable workstation architecture note for {id}.",
        SubmittedBy = "synthetic-agent",
        Kind = AgentMemoryKind.Observation,
        Evidence = new MemoryEvidence
        {
            SourceType = "synthetic-session",
            SourceId = "session-1",
            Locator = $"turn/{id}"
        },
        Uncertainty = "Agent observation only."
    };

    private static AgentMemoryRecord ActiveMemory(string id, string scope) =>
        AgentMemoryFactory.Create(Submission(id, scope), Now) with
        {
            Lifecycle = MemoryLifecycle.Active
        };
}
