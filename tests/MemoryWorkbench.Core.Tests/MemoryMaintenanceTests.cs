using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class MemoryMaintenanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);
    private readonly MemoryMaintenancePlanner _planner = new();

    [Fact]
    public void Reverse_replay_chain_traverses_mixed_links_once_without_binding_its_sources()
    {
        var root = Memory("root", AgentMemoryKind.Correction) with { Authority = MemoryAuthority.OwnerCorrection };
        var seed = Memory("0", AgentMemoryKind.Observation) with { Uncertainty = "  TEXT  for root " };
        var chain = Enumerable.Range(1, 10000).Reverse().Select(i =>
        {
            var child = Memory(i.ToString(), AgentMemoryKind.Observation);
            return i % 2 == 0 ? child with { RelatedMemoryId = (i - 1).ToString() }
                : child with { DuplicateOfMemoryId = (i - 1).ToString() };
        }).ToArray();
        var facts = new OwnerFactIndex([.. chain, seed, root]);
        Assert.True(facts.Blocks(seed));
        Assert.All(chain, item => Assert.True(facts.IsProtected(item.Id)));
        Assert.False(facts.Blocks(chain[0] with { RelatedMemoryId = null }));
        Assert.False(facts.Blocks(seed with { Uncertainty = "An unrelated caveat." }));
    }

    [Fact]
    public void Cancellation_interrupts_index_construction_before_reading_the_remaining_ledger()
    {
        using var cancellation = new CancellationTokenSource();
        IEnumerable<AgentMemoryRecord> Records()
        {
            yield return Memory("first", AgentMemoryKind.Observation);
            cancellation.Cancel();
            yield return Memory("second", AgentMemoryKind.Observation);
            throw new InvalidOperationException("Read past cancellation.");
        }

        Assert.Throws<OperationCanceledException>(() => new OwnerFactIndex(Records(), cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => OwnerFactIndex.ForDiscussion([], cancellation.Token));
        var target = Memory("target", AgentMemoryKind.Observation);
        var owner = Memory("owner", AgentMemoryKind.Correction);
        Assert.Throws<OperationCanceledException>(() =>
            OwnerFactIndex.ConflictsWithOtherFact([target], owner, target, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() =>
            OwnerFactIndex.ReusesEvidence([target], target, owner.Evidence, cancellation.Token));
        var facts = new OwnerFactIndex([]);
        Assert.Throws<OperationCanceledException>(() =>
            facts.RebindDuplicates([target], facts, Now, cancellation.Token).ToArray());
        Assert.Throws<OperationCanceledException>(() => _planner.Plan(
            Command("cancel", MaintenanceRole.Curator, 10), [], cancellationToken: cancellation.Token));
    }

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
    public void Agent_hint_on_a_corrected_predecessor_cannot_reserve_an_unrelated_owner_key()
    {
        var original = Memory("original", AgentMemoryKind.Observation) with
        {
            FactKey = "garden",
            Uncertainty = "Could be roses.",
            RelatedMemoryId = "plants",
            Lifecycle = MemoryLifecycle.Superseded,
            SupersededByMemoryId = "system"
        };
        var system = Memory("system", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = original.Id,
            FactKey = "workstation.os",
            Authority = MemoryAuthority.OwnerCorrection,
            Decision = new OwnerFactDecision("workstation.os", FactDisposition.Transition, Now, "revision", "digest", [])
        };
        var target = Memory("plants", AgentMemoryKind.Observation);
        var garden = Memory("garden", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = target.Id,
            FactKey = "garden",
            Authority = MemoryAuthority.OwnerCorrection,
            Decision = new OwnerFactDecision("garden", FactDisposition.Transition, Now, "revision", "digest",
                [OwnerFactIndex.AliasDigest("roses")])
        };
        Assert.False(OwnerFactIndex.ConflictsWithOtherFact([original, system, target], garden, target));
        Assert.True(OwnerFactIndex.ConflictsWithOtherFact([original, system, target],
            garden with { Text = original.Text }, target));
        var withdrawal = system with
        {
            Id = "withdraw",
            RelatedMemoryId = system.Id,
            Decision = system.Decision with { Disposition = FactDisposition.Forget }
        };
        Assert.False(OwnerFactIndex.ConflictsWithOtherFact([original, system, target, garden], withdrawal, system));
    }

    [Theory]
    [InlineData("workstation.os", null, false)]
    [InlineData("workstation.os", null, true)]
    [InlineData(null, "old", false)]
    [InlineData(null, "old", true)]
    [InlineData(null, null, false)]
    [InlineData(null, null, true)]
    public void Independent_evidence_survives_a_later_owner_binding(string? key, string? related, bool semantic)
    {
        var old = Memory("old", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active };
        var hint = Memory("hint", AgentMemoryKind.Observation) with
        {
            FactKey = key,
            RelatedMemoryId = related,
            Lifecycle = MemoryLifecycle.Active
        };
        if (key is null && related is null)
            hint = hint with { Evidence = old.Evidence };
        var independent = Memory("independent", AgentMemoryKind.Observation) with
        {
            Text = semantic ? "A paraphrase of the independent observation." : hint.Text
        };
        var plan = _planner.Plan(Command("before", MaintenanceRole.Curator, 10), [hint, independent],
            semanticAssessments: semantic ? [new SemanticCuratorAssessment(independent.Id,
                SemanticCuratorRelation.SemanticDuplicate, hint.Id, "similar", "fixture")] : []);
        var retained = Assert.Single(plan.Transitions).After;
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Active,
            Decision = new OwnerFactDecision("workstation.os", FactDisposition.Transition, Now, "revision", "digest", [])
        };
        old = old with { Lifecycle = MemoryLifecycle.Superseded };
        owner = owner with { RelatedMemoryId = old.Id };
        if (key is null && related is null)
        {
            Assert.Equal(MemoryLifecycle.Duplicate, retained.Lifecycle);
            var after = new OwnerFactIndex([owner, old, hint, retained]);
            retained = Assert.Single(after.RebindDuplicates([old, hint, retained], new OwnerFactIndex([]), Now));
        }
        Assert.Equal(MemoryLifecycle.Active, retained.Lifecycle);
        var context = new ProjectContextComposer().Compose(owner.Project, [], [owner, old, hint, retained]);
        Assert.Contains(context.Memories, item => item.Id == independent.Id);
        Assert.DoesNotContain(context.Memories, item => item.Id == hint.Id);
    }

    [Fact]
    public void Rebinding_prefers_an_existing_current_copy_of_a_semantic_duplicate()
    {
        var old = Memory("old", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Superseded };
        var first = Memory("first", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active, Evidence = old.Evidence };
        var duplicate = Memory("duplicate", AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Duplicate,
            DuplicateOfMemoryId = first.Id
        };
        var current = Memory("current", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active, Text = duplicate.Text };
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Active,
            RelatedMemoryId = old.Id
        };
        var after = new OwnerFactIndex([owner, old, first, duplicate, current]);
        var changed = Assert.Single(after.RebindDuplicates([old, first, duplicate, current], new OwnerFactIndex([]), Now));
        Assert.Equal(MemoryLifecycle.Duplicate, changed.Lifecycle);
        Assert.Equal(current.Id, changed.DuplicateOfMemoryId);
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(true, 1)]
    public void Pending_owner_duplicate_cannot_supersede_an_independent_target(bool caveat, int offset)
    {
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Active
        };
        var other = Memory("other", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active };
        var duplicate = Memory("opaque", AgentMemoryKind.Observation);
        var retry = Memory("retry", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = other.Id,
            SubmittedAtUtc = Now.AddSeconds(offset),
            Text = caveat ? "Independent text." : duplicate.Text,
            Uncertainty = caveat ? duplicate.Text : null,
            Evidence = duplicate.Evidence
        };
        var plan = _planner.Plan(Command("batch", MaintenanceRole.Curator, 10), [owner, other, duplicate, retry],
            semanticAssessments: [new SemanticCuratorAssessment(duplicate.Id, SemanticCuratorRelation.SemanticDuplicate,
                owner.Id, "equivalent", "fixture")]);
        var changes = plan.Transitions.ToDictionary(item => item.After.Id, item => item.After);
        Assert.Equal(MemoryLifecycle.Active, changes.GetValueOrDefault(other.Id, other).Lifecycle);
        Assert.Equal(MemoryLifecycle.Duplicate, changes[duplicate.Id].Lifecycle);
        Assert.Equal(owner.Id, changes[duplicate.Id].DuplicateOfMemoryId);
        Assert.Equal(MemoryLifecycle.Disputed, changes[retry.Id].Lifecycle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stale_duplicate_advice_blocks_exact_retries_in_both_fields(bool withdrawn)
    {
        var old = Memory("old", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Superseded };
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = old.Id,
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = withdrawn ? MemoryLifecycle.Excluded : MemoryLifecycle.Active,
            Decision = new OwnerFactDecision("workstation.os", withdrawn ? FactDisposition.Forget : FactDisposition.Transition,
                Now, "revision", "digest", [])
        };
        var opaque = Memory("opaque", AgentMemoryKind.Observation);
        var retry = opaque with { Id = "fresh", Text = "Monitor attached.", Uncertainty = opaque.Text };
        var first = _planner.Plan(Command("stale", MaintenanceRole.Curator, 10), [owner, old, retry, opaque],
            semanticAssessments: [new SemanticCuratorAssessment(opaque.Id, SemanticCuratorRelation.SemanticDuplicate,
                old.Id, "stale", "fixture")]);
        Assert.All(first.Transitions, item => Assert.Equal(MemoryLifecycle.Disputed, item.After.Lifecycle));
        var saved = first.Transitions.Single(item => item.After.Id == opaque.Id).After;
        Assert.Equal(old.Id, saved.DuplicateOfMemoryId);
        Assert.Equal(old.Id, saved.RelatedMemoryId);
        var second = _planner.Plan(Command("again", MaintenanceRole.Curator, 10),
            [owner, old, saved, opaque with { Id = "text" }, retry with { Id = "uncertainty" }]);
        Assert.Equal(2, second.Transitions.Count);
        Assert.All(second.Transitions, item => Assert.Equal(MemoryLifecycle.Disputed, item.After.Lifecycle));
    }

    [Theory]
    [InlineData(MemoryLifecycle.Duplicate)]
    [InlineData(MemoryLifecycle.Excluded)]
    public void Known_semantic_duplicate_cannot_return_under_a_fresh_id_after_withdrawal(MemoryLifecycle lifecycle)
    {
        var old = Memory("old", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Superseded };
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Excluded,
            RelatedMemoryId = old.Id,
            Decision = new OwnerFactDecision("workstation.os", FactDisposition.Forget, Now, "revision", "digest", [])
        };
        var duplicate = Memory("duplicate", AgentMemoryKind.Observation) with
        {
            Lifecycle = lifecycle,
            DuplicateOfMemoryId = old.Id
        };
        var replay = Memory("replay", AgentMemoryKind.Observation) with { Text = duplicate.Text, Evidence = duplicate.Evidence };
        var plan = _planner.Plan(Command("withdrawn", MaintenanceRole.Curator, 10), [owner, old, duplicate, replay]);
        Assert.Equal(MemoryLifecycle.Disputed, Assert.Single(plan.Transitions).After.Lifecycle);
        var caveat = replay with { Text = "Independent evidence.", Uncertainty = duplicate.Text };
        var facts = new OwnerFactIndex([owner, old, duplicate]);
        Assert.True(facts.Blocks(caveat));
        Assert.False(facts.Blocks(caveat with { Uncertainty = null }));
        Assert.False(facts.Blocks(caveat with { Evidence = old.Evidence with { Locator = "fresh" } }));
        var retry = _planner.Plan(Command("retry", MaintenanceRole.Curator, 10), [owner, old, duplicate, caveat]);
        Assert.Equal(MemoryLifecycle.Disputed, Assert.Single(retry.Transitions).After.Lifecycle);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Semantic_supersession_preserves_a_conflicting_submitted_link_before_binding(bool supported, bool owner)
    {
        var original = Memory("original", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active };
        var other = Memory("other", owner ? AgentMemoryKind.Correction : AgentMemoryKind.Observation) with
        {
            Lifecycle = MemoryLifecycle.Active,
            Authority = owner ? MemoryAuthority.OwnerCorrection : MemoryAuthority.AgentObservation,
            Verification = supported ? MemoryVerification.Supported : MemoryVerification.Unverified
        };
        var pending = Memory("linked", AgentMemoryKind.Observation) with { RelatedMemoryId = original.Id };
        var plan = _planner.Plan(Command("linked", MaintenanceRole.Curator, 10), [original, other, pending],
            semanticAssessments: [new SemanticCuratorAssessment(pending.Id, SemanticCuratorRelation.Supersedes,
                other.Id, "redirect", "fixture")]);
        var updated = Assert.Single(plan.Transitions).After;
        Assert.Equal(MemoryLifecycle.Disputed, updated.Lifecycle);
        Assert.Equal(original.Id, updated.RelatedMemoryId);
    }

    [Fact]
    public void Advice_cannot_redirect_a_protected_descendant_to_supersede_an_independent_claim()
    {
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Active
        };
        var replay = Memory("a", AgentMemoryKind.Observation);
        var child = Memory("b", AgentMemoryKind.Observation) with { RelatedMemoryId = replay.Id };
        var other = Memory("c", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active };
        var plan = _planner.Plan(Command("redirect", MaintenanceRole.Curator, 10), [owner, replay, child, other],
            semanticAssessments: [
                new SemanticCuratorAssessment(replay.Id, SemanticCuratorRelation.Contradicts, owner.Id, "conflict", "fixture"),
                new SemanticCuratorAssessment(child.Id, SemanticCuratorRelation.Supersedes, other.Id, "redirect", "fixture")
            ]);
        Assert.Equal(2, plan.Transitions.Count);
        Assert.All(plan.Transitions, item => Assert.Equal(MemoryLifecycle.Disputed, item.After.Lifecycle));
        Assert.Equal(replay.Id, plan.Transitions.Single(item => item.After.Id == child.Id).After.RelatedMemoryId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Protected_advice_survives_a_conflicting_link_across_curator_runs(bool withdrawn)
    {
        var old = Memory("old", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Superseded };
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = old.Id,
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = withdrawn ? MemoryLifecycle.Excluded : MemoryLifecycle.Active,
            Decision = new OwnerFactDecision("workstation.os", withdrawn ? FactDisposition.Forget : FactDisposition.Transition,
                Now, "revision", "digest", [])
        };
        var other = Memory("other", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Active };
        var replay = Memory("opaque", AgentMemoryKind.Observation) with { RelatedMemoryId = other.Id };
        var first = _planner.Plan(Command("first", MaintenanceRole.Curator, 10), [owner, old, other, replay],
            semanticAssessments: [new SemanticCuratorAssessment(replay.Id, SemanticCuratorRelation.Contradicts,
                withdrawn ? old.Id : owner.Id, "conflict", "fixture")]);
        var disputed = Assert.Single(first.Transitions).After;
        Assert.Equal(MemoryLifecycle.Disputed, disputed.Lifecycle);
        Assert.Equal(other.Id, disputed.RelatedMemoryId);
        var saved = System.Text.Json.JsonSerializer.Deserialize<AgentMemoryRecord>(
            System.Text.Json.JsonSerializer.Serialize(disputed))!;
        var child = Memory("child", AgentMemoryKind.Correction) with { RelatedMemoryId = saved.Id };
        var second = _planner.Plan(Command("second", MaintenanceRole.Curator, 10), [old, owner, other, saved, child]);
        Assert.Equal(MemoryLifecycle.Disputed, Assert.Single(second.Transitions).After.Lifecycle);
        Assert.False(new OwnerFactIndex([old, owner, other, saved]).Blocks(other));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Curator_protects_descendants_of_newly_disputed_links_in_the_same_batch(int offset)
    {
        var original = Memory("old", AgentMemoryKind.Observation) with { Lifecycle = MemoryLifecycle.Superseded };
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Active,
            RelatedMemoryId = original.Id
        };
        var replay = Memory("opaque", AgentMemoryKind.Observation);
        var child = Memory("child", AgentMemoryKind.Correction) with
        {
            RelatedMemoryId = replay.Id,
            SubmittedAtUtc = Now.AddSeconds(offset)
        };
        var plan = _planner.Plan(Command("batch", MaintenanceRole.Curator, 10), [owner, original, replay, child],
            semanticAssessments: [new SemanticCuratorAssessment(replay.Id, SemanticCuratorRelation.Contradicts,
                original.Id, "stale", "fixture")]);
        Assert.Equal(2, plan.Transitions.Count);
        Assert.All(plan.Transitions, item => Assert.Equal(MemoryLifecycle.Disputed, item.After.Lifecycle));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Blocked_replay_cannot_claim_an_independent_observations_text_or_source(bool poisonFirst)
    {
        var owner = Memory("owner", AgentMemoryKind.Correction) with
        {
            Authority = MemoryAuthority.OwnerCorrection,
            Lifecycle = MemoryLifecycle.Active,
            Decision = new OwnerFactDecision("workstation.os", FactDisposition.Transition, Now, "revision", "digest", [])
        };
        var independent = Memory("independent", AgentMemoryKind.Observation) with
        {
            Text = "The garden has roses.",
            Lifecycle = poisonFirst ? MemoryLifecycle.Pending : MemoryLifecycle.Active
        };
        var poison = Memory("poison", AgentMemoryKind.Observation) with
        {
            FactKey = owner.Decision.FactKey,
            Text = independent.Text,
            Lifecycle = poisonFirst ? MemoryLifecycle.Disputed : MemoryLifecycle.Pending
        };
        var facts = new OwnerFactIndex([owner, independent, poison]);
        Assert.True(facts.Blocks(poison));
        Assert.False(facts.Blocks(independent));
        Assert.False(facts.Blocks("An independent discussion.", poison.Evidence.SourceId, poison.Evidence.Locator));
        var plan = _planner.Plan(Command("poison", MaintenanceRole.Curator, 10), [owner, poison, independent]);
        var updated = Assert.Single(plan.Transitions).After;
        Assert.Equal(poisonFirst ? MemoryLifecycle.Active : MemoryLifecycle.Disputed, updated.Lifecycle);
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
