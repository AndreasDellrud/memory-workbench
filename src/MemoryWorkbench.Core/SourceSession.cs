namespace MemoryWorkbench.Core;

public sealed record SourceSession(
    string Format,
    string SourceId,
    bool Synthetic,
    string Project,
    IReadOnlyList<SourceRecord> Records);

public sealed record SourceRecord(
    string Id,
    int Sequence,
    string Actor,
    string Kind,
    string Text,
    string? Revision,
    IReadOnlyList<string> References,
    string? MessageId,
    bool? Passed);

public sealed class SourceFormatException(string message, Exception? innerException = null)
    : Exception(message, innerException);
