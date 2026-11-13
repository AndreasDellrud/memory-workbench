using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryWorkbench.Core;

public sealed class SessionFixtureParser
{
    public const string SupportedFormat = "memory-workbench-synthetic-session-v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false
    };

    public SourceSession Parse(ReadOnlySpan<byte> content)
    {
        SessionEnvelope envelope;

        try
        {
            envelope = JsonSerializer.Deserialize<SessionEnvelope>(content, JsonOptions)
                ?? throw new SourceFormatException("The source must be a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new SourceFormatException($"The source is not valid JSON: {exception.Message}", exception);
        }

        if (!string.Equals(envelope.Format, SupportedFormat, StringComparison.Ordinal))
        {
            throw new SourceFormatException($"Unsupported source format. Expected '{SupportedFormat}'.");
        }

        if (envelope.Synthetic is not true)
        {
            throw new SourceFormatException("This baseline importer accepts only explicitly synthetic fixtures.");
        }

        if (string.IsNullOrWhiteSpace(envelope.SourceId) || string.IsNullOrWhiteSpace(envelope.Project))
        {
            throw new SourceFormatException("The source must include non-empty source_id and project values.");
        }

        if (envelope.Records is null || envelope.Records.Count == 0)
        {
            throw new SourceFormatException("The source must contain at least one record.");
        }

        var records = envelope.Records.Select(ToSourceRecord).ToArray();
        ValidateRecords(records);

        return new SourceSession(
            SupportedFormat,
            envelope.SourceId,
            envelope.Synthetic.Value,
            envelope.Project,
            records);
    }

    private static SourceRecord ToSourceRecord(RecordEnvelope record)
    {
        if (string.IsNullOrWhiteSpace(record.Id)
            || record.Sequence is null or <= 0
            || string.IsNullOrWhiteSpace(record.Actor)
            || string.IsNullOrWhiteSpace(record.Kind)
            || record.Text is null)
        {
            throw new SourceFormatException("Every record requires a non-empty id, actor, kind, text, and positive sequence.");
        }

        if (!CandidateKinds.IsSupported(record.Kind))
        {
            throw new SourceFormatException($"Record '{record.Id}' has unsupported kind '{record.Kind}'.");
        }

        return new SourceRecord(
            record.Id,
            record.Sequence.Value,
            record.Actor,
            record.Kind,
            record.Text,
            record.Revision,
            record.References ?? [],
            record.MessageId,
            record.Passed);
    }

    private static void ValidateRecords(IReadOnlyList<SourceRecord> records)
    {
        var duplicateId = records.GroupBy(record => record.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateId is not null)
        {
            throw new SourceFormatException($"The source contains duplicate record id '{duplicateId.Key}'.");
        }

        var duplicateSequence = records.GroupBy(record => record.Sequence)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateSequence is not null)
        {
            throw new SourceFormatException($"The source contains duplicate sequence number '{duplicateSequence.Key}'.");
        }

        var ids = records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var record in records)
        {
            foreach (var reference in record.References)
            {
                if (!ids.Contains(reference))
                {
                    throw new SourceFormatException($"Record '{record.Id}' references missing record '{reference}'.");
                }
            }
        }
    }

    private sealed class SessionEnvelope
    {
        [JsonPropertyName("format")]
        public string? Format { get; init; }

        [JsonPropertyName("source_id")]
        public string? SourceId { get; init; }

        [JsonPropertyName("synthetic")]
        public bool? Synthetic { get; init; }

        [JsonPropertyName("project")]
        public string? Project { get; init; }

        [JsonPropertyName("records")]
        public List<RecordEnvelope>? Records { get; init; }
    }

    private sealed class RecordEnvelope
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("sequence")]
        public int? Sequence { get; init; }

        [JsonPropertyName("actor")]
        public string? Actor { get; init; }

        [JsonPropertyName("kind")]
        public string? Kind { get; init; }

        [JsonPropertyName("text")]
        public string? Text { get; init; }

        [JsonPropertyName("revision")]
        public string? Revision { get; init; }

        [JsonPropertyName("references")]
        public List<string>? References { get; init; }

        [JsonPropertyName("message_id")]
        public string? MessageId { get; init; }

        [JsonPropertyName("passed")]
        public bool? Passed { get; init; }
    }
}
