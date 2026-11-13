using System.IO;

namespace MemoryWorkbench.Core;

public sealed class SourceParserDispatcher
{
    private readonly SessionFixtureParser _fixtureParser = new();
    private readonly CodexRolloutParser _codexRolloutParser = new();

    public SourceSession Parse(string archivedFileName, ReadOnlySpan<byte> content)
    {
        return Path.GetExtension(archivedFileName).ToLowerInvariant() switch
        {
            ".json" => _fixtureParser.Parse(content),
            ".jsonl" => _codexRolloutParser.Parse(content),
            _ => throw new SourceFormatException(
                $"Unsupported source file extension '{Path.GetExtension(archivedFileName)}'. Expected .json or .jsonl.")
        };
    }
}
