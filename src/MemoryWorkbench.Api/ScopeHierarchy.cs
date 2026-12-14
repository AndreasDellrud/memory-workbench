using MemoryWorkbench.Core;

namespace MemoryWorkbench.Api;

/// <summary>Startup snapshot of explicit project links. Permissions are configured separately.</summary>
internal sealed class ScopeHierarchy
{
    internal const int MaximumDepth = 8;
    private readonly Dictionary<string, string> _parents = new(StringComparer.Ordinal);

    internal ScopeHierarchy(IConfiguration configuration)
    {
        foreach (var link in Entries(configuration.GetSection("ScopeHierarchy")))
        {
            var child = Project(link.GetSection("Child"));
            var parent = Project(link.GetSection("Parent"));
            if (!string.IsNullOrEmpty(link.Value) || link.GetChildren().Count() != 2 || !_parents.TryAdd(child, parent))
                throw new InvalidOperationException("Each hierarchy child requires exactly one parent.");
        }

        // Validate every possible starting point, including disconnected components.
        foreach (var child in _parents.Keys)
            _ = Ancestors(child).Count();
    }

    internal IEnumerable<string> Ancestors(string child)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { child };
        while (_parents.TryGetValue(child, out var parent))
        {
            if (!seen.Add(parent) || seen.Count > MaximumDepth + 1)
                throw new InvalidOperationException($"Project hierarchy must be acyclic with at most {MaximumDepth} ancestors.");
            yield return parent;
            child = parent;
        }
    }

    internal static string Project(IConfigurationSection field)
    {
        if (field.Value is not { } value || field.GetChildren().Any() || value != value.Trim()
            || !MemoryScope.TryParse(value, MemoryScopeKind.Project, out _, out _))
            throw new InvalidOperationException("Hierarchy entries require exact project keys.");
        return value;
    }

    internal static IEnumerable<IConfigurationSection> Entries(IConfigurationSection section)
    {
        if (!string.IsNullOrEmpty(section.Value))
            throw new InvalidOperationException($"{section.Key} must be an array.");
        var index = 0;
        foreach (var entry in section.GetChildren())
        {
            if (entry.Key != index.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException($"{section.Key} must be an indexed array.");
            yield return entry;
            index++;
        }
    }
}
