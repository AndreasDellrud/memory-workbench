using System.Text.RegularExpressions;

namespace MemoryWorkbench.Core;

public static partial class MemoryTags
{
    public const int MaximumCount = 5;

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();

    public static string[] Normalize(IReadOnlyList<string>? tags, bool requireTag = false)
    {
        if (tags is null || tags.Count == 0)
        {
            if (requireTag)
                throw new ArgumentException("Supply at least one tag.", nameof(tags));
            return [];
        }

        if (tags.Count > MaximumCount)
            throw new ArgumentException($"Supply at most {MaximumCount} tags.", nameof(tags));

        var normalized = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            var slug = tag?.Trim().ToLowerInvariant();
            if (slug is null || !Slug().IsMatch(slug))
                throw new ArgumentException("Each tag must be a slug of 1 to 32 ASCII letters, digits, dots, underscores or hyphens, beginning with a letter or digit.", nameof(tags));
            normalized.Add(slug);
        }

        return normalized.ToArray();
    }
}
