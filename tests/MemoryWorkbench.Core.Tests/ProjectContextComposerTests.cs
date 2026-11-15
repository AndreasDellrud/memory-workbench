using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Core.Tests;

public sealed class ProjectContextComposerTests
{
    private readonly ProjectContextComposer _composer = new();

    [Fact]
    public void Returns_only_accepted_candidates_from_the_exact_project_scope()
    {
        var candidates = new[]
        {
            Candidate("accepted", "/work/a", CandidateCategory.Assertion, ReviewDecision.Accepted),
            Candidate("pending", "/work/a", CandidateCategory.Assertion, ReviewDecision.Pending),
            Candidate("rejected", "/work/a", CandidateCategory.Assertion, ReviewDecision.Rejected),
            Candidate("other-project", "/work/b", CandidateCategory.Assertion, ReviewDecision.Accepted)
        };

        var context = _composer.Compose("/work/a", candidates);

        Assert.False(context.Abstained);
        Assert.Equal("accepted", Assert.Single(context.Findings).Id);
        Assert.DoesNotContain(context.Findings, candidate => candidate.Project != "/work/a");
        Assert.Contains("No cross-project", context.Scope);
    }

    [Fact]
    public void Keeps_an_accepted_superseded_claim_inspectable_but_not_current()
    {
        var claim = Candidate(
            "claim",
            "/work/a",
            CandidateCategory.Assertion,
            ReviewDecision.Accepted,
            supersededByCandidateIds: ["correction"]);
        var correction = Candidate(
            "correction",
            "/work/a",
            CandidateCategory.Correction,
            ReviewDecision.Accepted,
            supersedesCandidateIds: ["claim"]);

        var context = _composer.Compose("/work/a", [claim, correction]);

        Assert.Equal("correction", Assert.Single(context.Findings).Id);
        Assert.Equal("claim", Assert.Single(context.SupersededFindings).Id);
    }

    [Fact]
    public void Rejected_correction_does_not_silently_supersede_an_accepted_claim()
    {
        var claim = Candidate(
            "claim",
            "/work/a",
            CandidateCategory.Assertion,
            ReviewDecision.Accepted,
            supersededByCandidateIds: ["rejected-correction"]);
        var rejectedCorrection = Candidate(
            "rejected-correction",
            "/work/a",
            CandidateCategory.Correction,
            ReviewDecision.Rejected,
            supersedesCandidateIds: ["claim"]);

        var context = _composer.Compose("/work/a", [claim, rejectedCorrection]);

        Assert.Equal("claim", Assert.Single(context.Findings).Id);
        Assert.Empty(context.SupersededFindings);
    }

    [Fact]
    public void Separates_source_requests_and_abstains_when_no_reviewed_finding_exists()
    {
        var request = Candidate("request", "/work/a", CandidateCategory.Request, ReviewDecision.Accepted);

        var context = _composer.Compose("/work/a", [request]);

        Assert.True(context.Abstained);
        Assert.NotNull(context.AbstentionReason);
        Assert.Equal("request", Assert.Single(context.SourceRequests).Id);
        Assert.Empty(context.Findings);
        Assert.Contains("no execution or permission authority", context.Authority);
    }

    [Fact]
    public void Retrieves_active_agent_observations_with_explicit_authority_and_verification_state()
    {
        var memory = AgentMemory("memory", MemoryLifecycle.Active, MemoryVerification.Unverified);

        var context = _composer.Compose("/work/a", [], [memory]);

        Assert.False(context.Abstained);
        var retrieved = Assert.Single(context.Memories);
        Assert.Equal(MemoryAuthority.AgentObservation, retrieved.Authority);
        Assert.Equal(MemoryVerification.Unverified, retrieved.Verification);
        Assert.Contains("not verified facts or owner-approved decisions", context.Authority);
    }

    [Fact]
    public void Separates_disputed_and_stale_memory_from_current_retrieval()
    {
        var disputed = AgentMemory("disputed", MemoryLifecycle.Disputed, MemoryVerification.Refuted);
        var stale = AgentMemory("stale", MemoryLifecycle.Stale, MemoryVerification.Unverified);

        var context = _composer.Compose("/work/a", [], [disputed, stale]);

        Assert.True(context.Abstained);
        Assert.Empty(context.Memories);
        Assert.Equal("disputed", Assert.Single(context.DisputedMemories).Id);
        Assert.Equal("stale", Assert.Single(context.StaleMemories).Id);
    }

    [Fact]
    public void Expired_active_memory_is_never_returned_as_current_even_before_a_sweep_updates_it()
    {
        var expired = AgentMemory("expired-active", MemoryLifecycle.Active, MemoryVerification.Unverified) with
        {
            ValidUntilUtc = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };

        var context = _composer.Compose("/work/a", [], [expired]);

        Assert.True(context.Abstained);
        Assert.Empty(context.Memories);
        Assert.Equal(expired.Id, Assert.Single(context.StaleMemories).Id);
    }

    [Fact]
    public void Superseded_memories_preserve_rationale_and_provenance_without_preventing_abstention()
    {
        var original = AgentMemory("original", MemoryLifecycle.Superseded, MemoryVerification.Unverified) with
        {
            Text = "A separate deployment was rejected because offline operation was required.",
            ValidUntilUtc = DateTimeOffset.UnixEpoch,
            SupersededByMemoryId = "correction"
        };
        var context = _composer.Compose("/work/a", [], [original]);

        Assert.True(context.Abstained);
        Assert.Empty(context.Memories);
        Assert.Empty(context.StaleMemories);
        Assert.Equal(original, Assert.Single(context.SupersededMemories));
        Assert.Contains("historical evidence, never current", context.Authority);
    }

    [Fact]
    public void Historical_memory_includes_only_same_project_claims_and_keeps_corrections_current()
    {
        var original = AgentMemory("original", MemoryLifecycle.Superseded, MemoryVerification.Unverified);
        var correction = AgentMemory("correction", MemoryLifecycle.Active, MemoryVerification.Unverified) with
        {
            Kind = AgentMemoryKind.Correction,
            RelatedMemoryId = original.Id
        };
        var foreign = original with { Id = "foreign", Project = "/work/b" };
        var conversation = original with { Id = "banter", Kind = AgentMemoryKind.Conversation };
        var verification = original with { Id = "report", Kind = AgentMemoryKind.VerificationEvidence };

        var context = _composer.Compose("/work/a", [], [original, correction, foreign, conversation, verification]);

        Assert.False(context.Abstained);
        Assert.Equal(correction, Assert.Single(context.Memories));
        Assert.Equal(original, Assert.Single(context.SupersededMemories));
    }

    private static KnowledgeCandidate Candidate(
        string id,
        string project,
        CandidateCategory category,
        ReviewDecision decision,
        IReadOnlyList<string>? supersedesCandidateIds = null,
        IReadOnlyList<string>? supersededByCandidateIds = null)
    {
        return new KnowledgeCandidate
        {
            Id = id,
            ArchiveId = $"archive-{id}",
            SourceId = $"source-{id}",
            Project = project,
            SourceFormat = "test",
            SourceRecordId = $"record-{id}",
            SourceSequence = 1,
            Actor = "assistant",
            Category = category,
            Text = id,
            EvidenceLink = $"/evidence/{id}",
            EvidenceRecordIds = [$"record-{id}"],
            SupersedesCandidateIds = supersedesCandidateIds ?? [],
            SupersededByCandidateIds = supersededByCandidateIds ?? [],
            Validity = supersededByCandidateIds is { Count: > 0 }
                ? ClaimValidity.SupersededInSource
                : ClaimValidity.CurrentInSource,
            EvidenceLevel = EvidenceLevel.SourceAssertion,
            ReviewDecision = decision
        };
    }

    private static AgentMemoryRecord AgentMemory(
        string id,
        MemoryLifecycle lifecycle,
        MemoryVerification verification) => new()
        {
            Id = id,
            SubmissionId = $"submission-{id}",
            Project = "/work/a",
            Text = id,
            SubmittedBy = "agent",
            SubmittedAtUtc = DateTimeOffset.UtcNow,
            Kind = AgentMemoryKind.Observation,
            Authority = MemoryAuthority.AgentObservation,
            Evidence = new MemoryEvidence
            {
                SourceType = "synthetic-session",
                SourceId = "session-a",
                Locator = $"turn/{id}"
            },
            Lifecycle = lifecycle,
            Verification = verification
        };
}
