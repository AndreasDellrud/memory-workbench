using System.Text.Json;

namespace MemoryWorkbench.Core;

public sealed class CodexRolloutParser
{
    public const string SupportedFormat = "openai-codex-rollout-jsonl";
    private const string UserMessagePrefix = "## My request for Codex:";

    public SourceSession Parse(ReadOnlySpan<byte> content)
    {
        string? sourceId = null;
        string? workingDirectory = null;
        var sessionMetadataCount = 0;
        var records = new List<SourceRecord>();
        var lineNumber = 0;
        var start = 0;

        while (start < content.Length)
        {
            var remaining = content[start..];
            var newline = remaining.IndexOf((byte)'\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            lineNumber++;
            start = newline < 0 ? content.Length : start + newline + 1;

            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            if (IsBlankLine(line))
            {
                continue;
            }

            using var document = ParseLine(line, lineNumber);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "type", out var itemType))
            {
                continue;
            }

            switch (itemType)
            {
                case "session_meta":
                    sessionMetadataCount++;
                    if (sessionMetadataCount > 1)
                    {
                        throw LineError(lineNumber, "contains more than one session_meta record");
                    }

                    (sourceId, workingDirectory) = ParseSessionMetadata(root, lineNumber);
                    break;

                case "event_msg":
                    ParseEvent(root, lineNumber, records);
                    break;
            }
        }

        if (sessionMetadataCount == 0)
        {
            throw new SourceFormatException("The Codex rollout must contain exactly one session_meta record.");
        }

        return new SourceSession(
            SupportedFormat,
            sourceId!,
            Synthetic: false,
            workingDirectory!,
            records);
    }

    private static JsonDocument ParseLine(ReadOnlySpan<byte> line, int lineNumber)
    {
        try
        {
            return JsonDocument.Parse(line.ToArray());
        }
        catch (JsonException exception)
        {
            throw new SourceFormatException($"Line {lineNumber}: malformed JSON: {exception.Message}", exception);
        }
    }

    private static (string SourceId, string WorkingDirectory) ParseSessionMetadata(JsonElement root, int lineNumber)
    {
        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            throw LineError(lineNumber, "session_meta payload must be an object");
        }

        var id = GetOptionalString(payload, "id");
        var sessionId = GetOptionalString(payload, "session_id");
        var sourceId = !string.IsNullOrWhiteSpace(id) ? id : sessionId;
        var workingDirectory = GetOptionalString(payload, "cwd");

        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw LineError(lineNumber, "session_meta requires a non-empty id or session_id and a non-empty cwd");
        }

        return (sourceId, workingDirectory);
    }

    private static void ParseEvent(JsonElement root, int lineNumber, ICollection<SourceRecord> records)
    {
        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            throw LineError(lineNumber, "event_msg payload must be an object");
        }

        if (!TryGetString(payload, "type", out var eventType))
        {
            throw LineError(lineNumber, "event_msg payload requires a string type");
        }

        var (actor, kind) = eventType switch
        {
            "user_message" => ("user", "request"),
            "agent_message" => ("assistant", "claim"),
            _ => (null, null)
        };

        if (actor is null || kind is null)
        {
            return;
        }

        if (!TryGetString(payload, "message", out var message))
        {
            throw LineError(lineNumber, $"{eventType} payload requires a string message");
        }

        var text = eventType == "user_message"
            ? StripUserMessagePrefix(message)
            : message.Trim();
        if (text.Length == 0)
        {
            return;
        }

        records.Add(new SourceRecord(
            $"line-{lineNumber}",
            lineNumber,
            actor,
            kind,
            text,
            Revision: null,
            References: [],
            MessageId: null,
            Passed: null));
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        return TryGetString(element, propertyName, out var value) ? value : null;
    }

    private static string StripUserMessagePrefix(string message)
    {
        var prefixIndex = message.IndexOf(UserMessagePrefix, StringComparison.Ordinal);
        return prefixIndex < 0
            ? message.Trim()
            : message[(prefixIndex + UserMessagePrefix.Length)..].Trim();
    }

    private static bool IsBlankLine(ReadOnlySpan<byte> line)
    {
        foreach (var value in line)
        {
            if (value != (byte)' ' && value != (byte)'\t' && value != (byte)'\r')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static SourceFormatException LineError(int lineNumber, string message)
    {
        return new SourceFormatException($"Line {lineNumber}: {message}.");
    }
}
