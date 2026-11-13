namespace MemoryWorkbench.Core;

public sealed record ReviewSignal(string CandidateId, ReviewDecision Decision);

public sealed record ReviewDecisionEvent(
    string ArchiveId,
    string CandidateId,
    ReviewDecision Decision,
    string Reviewer);
