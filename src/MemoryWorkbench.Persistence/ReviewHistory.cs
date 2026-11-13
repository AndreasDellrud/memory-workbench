using MemoryWorkbench.Core;

namespace MemoryWorkbench.Persistence;

public sealed record ReviewHistory
{
    public required string Id { get; init; }
    public required string CandidateId { get; init; }
    public required string ArchiveId { get; init; }
    public required ReviewDecision Decision { get; init; }
    public required string Reviewer { get; init; }
    public required DateTimeOffset ReviewedAtUtc { get; init; }
}
