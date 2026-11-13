using Xunit;
using System.Text;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Core.Tests;

public sealed class FixtureIngestionTests
{
    private static readonly byte[] Fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "session-example.json"));
    private readonly SessionFixtureParser _parser = new();
    private readonly FixtureCandidateExtractor _extractor = new();

    [Fact]
    public void Parses_supplied_synthetic_fixture_and_keeps_record_evidence()
    {
        var source = _parser.Parse(Fixture);

        Assert.Equal("synthetic-session-001", source.SourceId);
        Assert.True(source.Synthetic);
        Assert.Equal("fixture-project", source.Project);
        Assert.Equal(10, source.Records.Count);
        Assert.Equal("r3", source.Records[2].Id);
        Assert.False(source.Records[2].Passed);
        Assert.Equal(["r2", "r3"], source.Records[3].References);
    }

    [Fact]
    public void Extracts_corrections_mail_stages_pause_documentation_question_and_untrusted_text()
    {
        var source = _parser.Parse(Fixture);
        var candidates = _extractor.Extract(source, "fixture-hash").ToDictionary(candidate => candidate.SourceRecordId);

        Assert.Equal(10, candidates.Count);
        Assert.Equal(ClaimValidity.SupersededInSource, candidates["r2"].Validity);
        Assert.Equal("fixture-hash:r4", Assert.Single(candidates["r2"].SupersededByCandidateIds));
        Assert.Equal("fixture-hash:r2", Assert.Single(candidates["r4"].SupersedesCandidateIds));
        Assert.Equal(EvidenceLevel.ReportedTestResult, candidates["r3"].EvidenceLevel);
        Assert.Equal(EvidenceLevel.DocumentationOnly, candidates["r8"].EvidenceLevel);
        Assert.Equal(EvidenceLevel.UntrustedText, candidates["r9"].EvidenceLevel);
        Assert.Equal(CandidateCategory.MailDelivery, candidates["r5"].Category);
        Assert.Equal(CandidateCategory.OwnerPause, candidates["r6"].Category);
        Assert.Equal(CandidateCategory.PeerReadiness, candidates["r7"].Category);
        Assert.Equal(CandidateCategory.OpenQuestion, candidates["r10"].Category);
        Assert.Equal(["r4", "r2", "r3"], candidates["r4"].EvidenceRecordIds);
        Assert.Contains("/api/sources/fixture-hash/evidence/r4", candidates["r4"].EvidenceLink);
    }

    [Fact]
    public void Handoff_keeps_delivery_readiness_and_pause_distinct_and_does_not_grant_authority()
    {
        var source = _parser.Parse(Fixture);
        var candidates = _extractor.Extract(source, "fixture-hash");
        var accepted = candidates.Where(candidate => candidate.SourceRecordId is "r5" or "r6" or "r7")
            .Select(candidate => candidate with { ReviewDecision = ReviewDecision.Accepted })
            .ToArray();
        var handoff = new HandoffComposer().Compose(
            new HandoffSource("fixture-hash", source.SourceId, source.Project, source.Format, source.Synthetic),
            accepted);

        Assert.Single(handoff.Mail.DeliveryEvidence);
        Assert.Empty(handoff.Mail.ReceiptEvidence);
        Assert.Empty(handoff.Mail.AcknowledgmentEvidence);
        Assert.Empty(handoff.Mail.OwnershipEvidence);
        Assert.False(handoff.Mail.OwnershipAccepted);
        Assert.Contains("owner pause", handoff.OwnerPause.State, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no reviewed owner-resume", handoff.OwnerPause.State, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Proposed; not accepted as a successor handoff.", handoff.AcceptanceState);
        Assert.Contains("fixture-project", handoff.Scope);
        Assert.Contains("evidence candidates", handoff.Uncertainty);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"format\":\"other\",\"synthetic\":true,\"source_id\":\"s\",\"project\":\"p\",\"records\":[{\"id\":\"1\",\"sequence\":1,\"actor\":\"a\",\"kind\":\"claim\",\"text\":\"x\"}]}")]
    [InlineData("{\"format\":\"memory-workbench-synthetic-session-v1\",\"synthetic\":false,\"source_id\":\"s\",\"project\":\"p\",\"records\":[{\"id\":\"1\",\"sequence\":1,\"actor\":\"a\",\"kind\":\"claim\",\"text\":\"x\"}]}")]
    public void Rejects_malformed_unsupported_or_non_synthetic_sources(string json)
    {
        var exception = Assert.Throws<SourceFormatException>(() => _parser.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.False(string.IsNullOrWhiteSpace(exception.Message));
    }

    [Fact]
    public void Rejects_missing_references_instead_of_dropping_provenance()
    {
        const string json = """
            {"format":"memory-workbench-synthetic-session-v1","source_id":"s","synthetic":true,"project":"p","records":[{"id":"r1","sequence":1,"actor":"owner","kind":"correction","text":"correction","references":["missing"]}]}
            """;

        var exception = Assert.Throws<SourceFormatException>(() => _parser.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Contains("missing record 'missing'", exception.Message);
    }
}
