using System.Security.Cryptography;
using System.Text.Json;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Persistence;

public enum AcceptedWorkState { Pending, Applied, Obsolete, Conflict }

public sealed record AcceptedReviewRequest
{
    public required string Id { get; init; }
    public required long Generation { get; init; }
    public required string Project { get; init; }
    public required string ArchiveId { get; init; }
    public required string CandidateId { get; init; }
    public ReviewDecision? Decision { get; init; }
    public string? Reviewer { get; init; }
    public required string WorkflowInstanceId { get; init; }
    public required int WorkflowVersion { get; init; }
    public required string PayloadSha256 { get; init; }
    public required DateTimeOffset AcceptedAtUtc { get; init; }
    public AcceptedWorkState State { get; init; }

    public static string RequestId(string archiveId, string candidateId) =>
        "review-" + AcceptedWorkIdentity.Hash(new { archiveId, candidateId });
}

public sealed record AcceptedMaintenanceRequest
{
    public const string InitialAttemptId = "submission";
    public const int DefaultMaxItems = 100;

    public required string Id { get; init; }
    public required long Generation { get; init; }
    public required string Project { get; init; }
    public required string MemoryId { get; init; }
    public required string AttemptId { get; init; }
    public required int MaxItems { get; init; }
    public required int WorkflowVersion { get; init; }
    public required string PayloadSha256 { get; init; }
    public required DateTimeOffset AcceptedAtUtc { get; init; }
    public AcceptedWorkState State { get; init; }

    public string WorkflowInstanceId => $"maintain-v2-{MemoryId}-{MemoryMaintenanceAttempt.Key(AttemptId)}";
    public string CuratorRunId => $"curator-{MemoryId}-{MemoryMaintenanceAttempt.Key(AttemptId)}";
    public string VerifierRunId => $"verifier-{MemoryId}-{MemoryMaintenanceAttempt.Key(AttemptId)}";
    public static string RequestId(string memoryId, string attemptId) =>
        $"maintenance-{memoryId}-{MemoryMaintenanceAttempt.Key(attemptId)}";
}

public sealed record AcceptedWorkGeneration
{
    public string Id { get; init; } = "capture";
    public long Value { get; init; }
}

internal static class AcceptedWorkIdentity
{
    internal static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

public sealed class AcceptedWorkConflictException(string requestId)
    : Exception($"Accepted request '{requestId}' already has a different immutable payload.");

public sealed record AcceptedWorkBatch(
    long StartGeneration, long CutoffGeneration,
    IReadOnlyList<AcceptedReviewRequest> Reviews,
    IReadOnlyList<AcceptedMaintenanceRequest> Maintenance);

public sealed record AcceptedWorkCounts(long Generation, int Pending, int BeyondCursor, int Conflicts);
