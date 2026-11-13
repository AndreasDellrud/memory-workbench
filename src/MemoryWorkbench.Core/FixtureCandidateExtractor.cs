namespace MemoryWorkbench.Core;

public sealed class FixtureCandidateExtractor
{
    public IReadOnlyList<KnowledgeCandidate> Extract(SourceSession source, string archiveId)
    {
        var recordById = source.Records.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var supersededBy = source.Records
            .Where(record => record.Kind == "correction")
            .SelectMany(correction => correction.References
                .Where(reference => recordById[reference].Kind == "claim")
                .Select(reference => (ClaimId: reference, CorrectionId: correction.Id)))
            .GroupBy(link => link.ClaimId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group.Select(link => link.CorrectionId).ToArray(),
                StringComparer.Ordinal);

        return source.Records
            .OrderBy(record => record.Sequence)
            .Select(record => ToCandidate(source, archiveId, record, supersededBy))
            .ToArray();
    }

    private static KnowledgeCandidate ToCandidate(
        SourceSession source,
        string archiveId,
        SourceRecord record,
        IReadOnlyDictionary<string, IReadOnlyList<string>> supersededBy)
    {
        var id = CandidateId(archiveId, record.Id);
        var category = ToCategory(record.Kind);
        var supersedes = record.Kind == "correction"
            ? record.References
                .Where(reference => source.Records.Any(candidate => candidate.Id == reference && candidate.Kind == "claim"))
                .Select(reference => CandidateId(archiveId, reference))
                .ToArray()
            : [];
        var supersededByIds = supersededBy.TryGetValue(record.Id, out var correctionIds)
            ? correctionIds.Select(correctionId => CandidateId(archiveId, correctionId)).ToArray()
            : [];

        return new KnowledgeCandidate
        {
            Id = id,
            ArchiveId = archiveId,
            SourceId = source.SourceId,
            Project = source.Project,
            SourceFormat = source.Format,
            SourceRecordId = record.Id,
            SourceSequence = record.Sequence,
            Actor = record.Actor,
            Category = category,
            Text = record.Text,
            EvidenceLink = $"/api/sources/{archiveId}/evidence/{Uri.EscapeDataString(record.Id)}",
            EvidenceRecordIds = record.References.Prepend(record.Id).Distinct(StringComparer.Ordinal).ToArray(),
            SupersedesCandidateIds = supersedes,
            SupersededByCandidateIds = supersededByIds,
            Validity = supersededByIds.Length == 0 ? ClaimValidity.CurrentInSource : ClaimValidity.SupersededInSource,
            EvidenceLevel = ToEvidenceLevel(category),
            ReviewDecision = ReviewDecision.Pending,
            ReportedTestPassed = record.Passed,
            Revision = record.Revision,
            MessageId = record.MessageId
        };
    }

    private static CandidateCategory ToCategory(string kind) => kind switch
    {
        "request" => CandidateCategory.Request,
        "claim" => CandidateCategory.Assertion,
        "test_result" => CandidateCategory.ReportedTestResult,
        "correction" => CandidateCategory.Correction,
        "mail_sent" => CandidateCategory.MailDelivery,
        "mail_received" => CandidateCategory.MailReceipt,
        "mail_acknowledged" => CandidateCategory.MailAcknowledgment,
        "ownership_accepted" => CandidateCategory.OwnershipAcceptance,
        "pause" => CandidateCategory.OwnerPause,
        "owner_resume" => CandidateCategory.OwnerResume,
        "readiness" => CandidateCategory.PeerReadiness,
        "documentation" => CandidateCategory.DocumentedGuidance,
        "untrusted_content" => CandidateCategory.UntrustedSourceContent,
        "open_question" => CandidateCategory.OpenQuestion,
        _ => throw new SourceFormatException($"Unsupported record kind '{kind}'.")
    };

    private static EvidenceLevel ToEvidenceLevel(CandidateCategory category) => category switch
    {
        CandidateCategory.ReportedTestResult => EvidenceLevel.ReportedTestResult,
        CandidateCategory.DocumentedGuidance => EvidenceLevel.DocumentationOnly,
        CandidateCategory.UntrustedSourceContent => EvidenceLevel.UntrustedText,
        _ => EvidenceLevel.SourceAssertion
    };

    public static string CandidateId(string archiveId, string sourceRecordId) => $"{archiveId}:{sourceRecordId}";
}
