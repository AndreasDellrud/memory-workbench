namespace MemoryWorkbench.Persistence;

public sealed record SourceArchive
{
    public required string Id { get; init; }
    public required string Sha256 { get; init; }
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required byte[] OriginalBytes { get; init; }
    public required DateTimeOffset ArchivedAtUtc { get; init; }
}
