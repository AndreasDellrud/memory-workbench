namespace MemoryWorkbench.Persistence;

public sealed record SourceDeletionRecord
{
    public required string Id { get; init; }
    public required string Sha256 { get; init; }
    public string? WorkflowInstanceId { get; init; }
    public required IngestionStatus PriorStatus { get; init; }
    public required int CandidateCount { get; init; }
    public required int ReviewHistoryCount { get; init; }
    public required DateTimeOffset DeletedAtUtc { get; init; }
}

public enum SourceDeletionOutcome
{
    Deleted,
    AlreadyDeleted,
    NotFound,
    HashMismatch,
    WorkflowNotTerminal,
    NotTerminal,
    InvalidState
}

public sealed record SourceDeletionResult(
    SourceDeletionOutcome Outcome,
    SourceDeletionRecord? Tombstone = null,
    IngestionStatus? CurrentStatus = null);

public sealed class SourcePreviouslyDeletedException(string archiveId)
    : Exception($"Source '{archiveId}' was previously deleted and cannot be re-imported.");
