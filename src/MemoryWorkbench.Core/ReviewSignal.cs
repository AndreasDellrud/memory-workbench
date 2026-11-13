namespace MemoryWorkbench.Core;

public sealed record ReviewSignal(string CandidateId, ReviewDecision Decision);
