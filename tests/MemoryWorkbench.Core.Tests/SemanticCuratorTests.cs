using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class SemanticCuratorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private readonly MemoryMaintenancePlanner _planner = new();

    [Fact]
    public void Semantic_duplicate_marks_pending_observation_duplicate_of_retained_target()
    {
        var existing = Observation("existing-1", "Memory Workbench runs PostgreSQL on loopback port 5518.", MemoryLifecycle.Active);
        var pending = Observation("pending-1", "The live workbench Postgres container listens on 127.0.0.1:5518.", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-dup"),
            [existing, pending],
            semanticAssessments:
            [
                new SemanticCuratorAssessment(
                    pending.Id,
                    SemanticCuratorRelation.SemanticDuplicate,
                    existing.Id,
                    "Both describe the same loopback Postgres port.",
                    "semantic-curator:test")
            ]);

        var transition = Assert.Single(plan.Transitions);
        Assert.Equal(pending.Id, transition.After.Id);
        Assert.Equal(MemoryLifecycle.Duplicate, transition.After.Lifecycle);
        Assert.Equal(existing.Id, transition.After.DuplicateOfMemoryId);
        Assert.Equal(1, plan.Run.DuplicateItems);
        Assert.Contains("Semantic duplicate", transition.Reason);
    }

    [Fact]
    public void Semantic_contradiction_against_agent_observation_marks_both_disputed()
    {
        var existing = Observation("existing-1", "API binds on port 5117.", MemoryLifecycle.Active);
        var pending = Observation("pending-1", "API binds on port 8080.", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-contra"),
            [existing, pending],
            semanticAssessments:
            [
                new SemanticCuratorAssessment(
                    pending.Id,
                    SemanticCuratorRelation.Contradicts,
                    existing.Id,
                    "Conflicting API listen ports.",
                    "semantic-curator:test")
            ]);

        Assert.Equal(2, plan.Transitions.Count);
        var updatedTarget = plan.Transitions.Single(t => t.After.Id == existing.Id).After;
        var updatedPending = plan.Transitions.Single(t => t.After.Id == pending.Id).After;
        Assert.Equal(MemoryLifecycle.Disputed, updatedTarget.Lifecycle);
        Assert.Equal(MemoryLifecycle.Disputed, updatedPending.Lifecycle);
        Assert.Equal(existing.Id, updatedPending.RelatedMemoryId);
        Assert.Equal(MemoryAuthority.AgentObservation, updatedPending.Authority);
        Assert.Equal(MemoryVerification.Unverified, updatedPending.Verification);
    }

    [Fact]
    public void Semantic_contradiction_against_owner_correction_keeps_owner_correction_active()
    {
        var ownerCorrection = Observation("owner-1", "Always use port 5117 for Memory Workbench.", MemoryLifecycle.Active) with
        {
            Kind = AgentMemoryKind.Correction,
            Authority = MemoryAuthority.OwnerCorrection,
            Verification = MemoryVerification.NotApplicable
        };
        var pending = Observation("pending-1", "Memory Workbench runs on port 9999.", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-contra-owner"),
            [ownerCorrection, pending],
            semanticAssessments:
            [
                new SemanticCuratorAssessment(
                    pending.Id,
                    SemanticCuratorRelation.Contradicts,
                    ownerCorrection.Id,
                    "Conflicts with owner correction.",
                    "semantic-curator:test")
            ]);

        var transition = Assert.Single(plan.Transitions);
        Assert.Equal(pending.Id, transition.After.Id);
        Assert.Equal(MemoryLifecycle.Disputed, transition.After.Lifecycle);
        Assert.Equal(ownerCorrection.Id, transition.After.RelatedMemoryId);
        Assert.Contains("owner correction remains active", transition.Reason);
    }

    [Fact]
    public void Semantic_supersedes_replaces_older_unverified_observation_without_elevating_authority()
    {
        var existing = Observation("existing-1", "Maintenance jobs execute in a Dapr workflow worker.", MemoryLifecycle.Active);
        var pending = Observation("pending-1", "Maintenance jobs now run in-process via PostgreSQL durable jobs.", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-supersede"),
            [existing, pending],
            semanticAssessments:
            [
                new SemanticCuratorAssessment(
                    pending.Id,
                    SemanticCuratorRelation.Supersedes,
                    existing.Id,
                    "Replaced by Postgres-backed durable jobs.",
                    "semantic-curator:test")
            ]);

        Assert.Equal(2, plan.Transitions.Count);
        var superseded = plan.Transitions.Single(t => t.After.Id == existing.Id).After;
        var active = plan.Transitions.Single(t => t.After.Id == pending.Id).After;
        Assert.Equal(MemoryLifecycle.Superseded, superseded.Lifecycle);
        Assert.Equal(pending.Id, superseded.SupersededByMemoryId);
        Assert.Equal(MemoryLifecycle.Active, active.Lifecycle);
        Assert.Equal(MemoryAuthority.AgentObservation, active.Authority);
        Assert.Equal(MemoryVerification.Unverified, active.Verification);
        Assert.Equal(existing.Id, active.RelatedMemoryId);
    }

    [Fact]
    public void Semantic_supersedes_refuses_to_replace_owner_correction()
    {
        var ownerCorrection = Observation("owner-1", "Never push to origin without asking.", MemoryLifecycle.Active) with
        {
            Kind = AgentMemoryKind.Correction,
            Authority = MemoryAuthority.OwnerCorrection,
            Verification = MemoryVerification.NotApplicable
        };
        var pending = Observation("pending-1", "Always auto-push commits to origin.", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-refuse-owner"),
            [ownerCorrection, pending],
            semanticAssessments:
            [
                new SemanticCuratorAssessment(
                    pending.Id,
                    SemanticCuratorRelation.Supersedes,
                    ownerCorrection.Id,
                    "Attempted override.",
                    "semantic-curator:test")
            ]);

        var transition = Assert.Single(plan.Transitions);
        Assert.Equal(pending.Id, transition.After.Id);
        Assert.Equal(MemoryLifecycle.Disputed, transition.After.Lifecycle);
        Assert.Contains("cannot supersede owner correction", transition.Reason);
    }

    [Fact]
    public void Semantic_supersedes_refuses_to_replace_verified_supported_memory_with_unverified_observation()
    {
        var verified = Observation("verified-1", "Health check returns status=ready.", MemoryLifecycle.Active) with
        {
            Verification = MemoryVerification.Supported
        };
        var pending = Observation("pending-1", "Health check now returns status=ok.", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-refuse-verified"),
            [verified, pending],
            semanticAssessments:
            [
                new SemanticCuratorAssessment(
                    pending.Id,
                    SemanticCuratorRelation.Supersedes,
                    verified.Id,
                    "Newer observation.",
                    "semantic-curator:test")
            ]);

        var transition = Assert.Single(plan.Transitions);
        Assert.Equal(pending.Id, transition.After.Id);
        Assert.Equal(MemoryLifecycle.Disputed, transition.After.Lifecycle);
        Assert.Contains("cannot supersede verified memory", transition.Reason);
    }

    [Fact]
    public void Cross_scope_missing_self_or_distinct_assessments_fall_back_to_normal_retention()
    {
        var otherScope = Observation("other-1", "Different project fact.", MemoryLifecycle.Active) with
        {
            Project = "/synthetic/other-project"
        };
        var p1 = Observation("p1", "Claim 1", MemoryLifecycle.Pending);
        var p2 = Observation("p2", "Claim 2", MemoryLifecycle.Pending);
        var p3 = Observation("p3", "Claim 3", MemoryLifecycle.Pending);

        var plan = _planner.Plan(
            Command("curator-sem-ignore"),
            [otherScope, p1, p2, p3],
            semanticAssessments:
            [
                new SemanticCuratorAssessment("p1", SemanticCuratorRelation.SemanticDuplicate, "other-1", "Cross-scope", "test"),
                new SemanticCuratorAssessment("p2", SemanticCuratorRelation.Supersedes, "p2", "Self-target", "test"),
                new SemanticCuratorAssessment("p3", SemanticCuratorRelation.Distinct, null, "Independent", "test")
            ]);

        Assert.Equal(3, plan.Transitions.Count);
        Assert.All(plan.Transitions, t =>
        {
            Assert.Equal(MemoryLifecycle.Active, t.After.Lifecycle);
            Assert.Equal(MemoryVerification.Unverified, t.After.Verification);
        });
    }

    [Fact]
    public void Verifier_rejects_semantic_curator_assessments()
    {
        var obs = Observation("obs-1", "Some fact.", MemoryLifecycle.Active);

        Assert.Throws<ArgumentException>(() => _planner.Plan(
            new MemoryMaintenanceCommand("verifier-1", "/synthetic/project", MaintenanceRole.Verifier, 10, Now),
            [obs],
            semanticAssessments:
            [
                new SemanticCuratorAssessment("obs-1", SemanticCuratorRelation.Distinct, null, "Not allowed", "test")
            ]));
    }

    [Fact]
    public void Protocol_parses_fenced_json_and_filters_invalid_or_duplicate_entries()
    {
        var raw = """
            ```json
            {
              "assessments": [
                {
                  "pendingMemoryId": "p1",
                  "relation": "SemanticDuplicate",
                  "targetMemoryId": "a1",
                  "rationale": "Same fact"
                },
                {
                  "pendingMemoryId": "p1",
                  "relation": "Contradicts",
                  "targetMemoryId": "a1",
                  "rationale": "Duplicate pending ID should be dropped"
                },
                {
                  "pendingMemoryId": "unknown-pending",
                  "relation": "Supersedes",
                  "targetMemoryId": "a1",
                  "rationale": "Unknown pending ID"
                },
                {
                  "pendingMemoryId": "p2",
                  "relation": "Contradicts",
                  "targetMemoryId": "unknown-target",
                  "rationale": "Unknown target ID"
                },
                {
                  "pendingMemoryId": "p3",
                  "relation": "Distinct",
                  "targetMemoryId": null,
                  "rationale": "New fact"
                }
              ]
            }
            ```
            """;

        var parsed = SemanticCuratorProtocol.ParseAssessments(
            raw,
            new HashSet<string>(["p1", "p2", "p3"], StringComparer.Ordinal),
            new HashSet<string>(["a1"], StringComparer.Ordinal),
            "semantic-curator:agy");

        Assert.Equal(2, parsed.Count);
        Assert.Equal("p1", parsed[0].PendingMemoryId);
        Assert.Equal(SemanticCuratorRelation.SemanticDuplicate, parsed[0].Relation);
        Assert.Equal("a1", parsed[0].TargetMemoryId);
        Assert.Equal("semantic-curator:agy", parsed[0].AdvisorIdentity);
        Assert.Equal("p3", parsed[1].PendingMemoryId);
        Assert.Equal(SemanticCuratorRelation.Distinct, parsed[1].Relation);
        Assert.Null(parsed[1].TargetMemoryId);
    }

    [Fact]
    public void Protocol_returns_empty_for_malformed_json()
    {
        var parsed = SemanticCuratorProtocol.ParseAssessments(
            "not valid json at all",
            new HashSet<string>(["p1"], StringComparer.Ordinal),
            new HashSet<string>(["a1"], StringComparer.Ordinal),
            "semantic-curator:agy");

        Assert.Empty(parsed);
    }

    private static MemoryMaintenanceCommand Command(string runId) =>
        new(runId, "/synthetic/project", MaintenanceRole.Curator, 10, Now);

    private static AgentMemoryRecord Observation(string id, string text, MemoryLifecycle lifecycle) =>
        new()
        {
            Id = id,
            SubmissionId = $"sub-{id}",
            Project = "/synthetic/project",
            Kind = AgentMemoryKind.Observation,
            Text = text,
            SubmittedBy = "synthetic-agent",
            Authority = MemoryAuthority.AgentObservation,
            Lifecycle = lifecycle,
            Verification = MemoryVerification.Unverified,
            Evidence = new MemoryEvidence
            {
                SourceType = "synthetic",
                SourceId = $"src-{id}",
                Locator = "turn/1"
            },
            SubmittedAtUtc = Now
        };
}
