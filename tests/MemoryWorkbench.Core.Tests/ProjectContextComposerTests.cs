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
}
