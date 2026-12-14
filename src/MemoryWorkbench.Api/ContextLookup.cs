using System.Buffers;
using System.Text;
using System.Globalization;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Api;

internal static class ContextLookup
{
    private static readonly HashSet<string> Parameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "project", "scope", "query", "limit", "tag", "tags", "includeAncestors"
    };

    internal static bool HasValidQueryKeys(IQueryCollection parameters) =>
        parameters["project"].Count + parameters["scope"].Count == 1
        && parameters.All(parameter => Parameters.Contains(parameter.Key)
            && (IsTagParameter(parameter.Key) || parameter.Value.Count == 1));

    internal static bool IsTagParameter(string name) =>
        name.Equals("tags", StringComparison.OrdinalIgnoreCase) || name.Equals("tag", StringComparison.OrdinalIgnoreCase);

    internal static string[]? ReadTags(IQueryCollection parameters)
    {
        if (!parameters.ContainsKey("tag") && !parameters.ContainsKey("tags"))
            return null;

        return parameters["tag"].Concat(parameters["tags"])
            .SelectMany(value => (value ?? "").Split(',')).ToArray();
    }

    internal static bool TryParseHttp(
        IQueryCollection parameters, out string? scope, out string? query, out int? limit,
        out bool includeAncestors, out string? error)
    {
        includeAncestors = false;
        scope = null;
        query = null;
        limit = null;
        error = null;
        if (!HasValidQueryKeys(parameters))
        {
            error = "Supply exactly one 'project' or 'scope' and only recognized context query parameters.";
            return false;
        }

        if (parameters.TryGetValue("includeAncestors", out var flag))
        {
            if (flag[0] is not ("true" or "false"))
            {
                error = "includeAncestors must be true or false.";
                return false;
            }
            includeAncestors = flag[0] == "true";
        }

        scope = parameters.TryGetValue("project", out var project) ? project[0] : parameters["scope"][0];
        if (parameters.TryGetValue("query", out var values))
            query = values[0];

        if (parameters.TryGetValue("limit", out values))
        {
            if (!int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                error = "limit must be an integer from 1 to 50.";
                return false;
            }
            limit = count;
        }

        return true;
    }

    internal static string[] Validate(string? query, int? limit, string[]? tags)
    {
        if (query is not null && !IsPrintableQuery(query))
            throw new ArgumentException("query must contain 1 to 200 printable characters.", nameof(query));
        if (limit is < 1 or > 50)
            throw new ArgumentException("limit must be an integer from 1 to 50.", nameof(limit));

        return MemoryTags.Normalize(tags, requireTag: tags is not null);
    }

    private static bool IsPrintableQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;

        var remaining = query.AsSpan();
        var count = 0;
        while (!remaining.IsEmpty)
        {
            if (++count > 200 || Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned)
                return false;

            remaining = remaining[consumed..];
        }

        return true;
    }
}
