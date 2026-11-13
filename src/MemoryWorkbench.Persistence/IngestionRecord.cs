namespace MemoryWorkbench.Persistence;

public enum IngestionStatus
{
    Archived,
    Processing,
    AwaitingReview,
    Reviewed,
    Failed
}

public sealed record IngestionRecord
{
    public required string Id { get; init; }
    public required string ArchiveId { get; init; }
    public required string WorkflowInstanceId { get; init; }
    public required IngestionStatus Status { get; init; }
    public string? SourceId { get; init; }
    public string? Project { get; init; }
    public string? SourceFormat { get; init; }
    public bool? Synthetic { get; init; }
    public int CandidateCount { get; init; }
    public string? Failure { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}
