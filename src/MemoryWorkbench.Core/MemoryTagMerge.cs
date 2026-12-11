namespace MemoryWorkbench.Core;

public sealed class MemoryTagMerge
{
    public MemoryTagMerge(string? scope, string? sourceTag, string? targetTag, string? reason = null)
    {
        Scope = MemoryScope.ParseExact(scope);
        if (Scope.Key.Any(char.IsControl))
            throw new ArgumentException("A scope cannot contain control characters.", nameof(scope));

        SourceTag = MemoryTags.Normalize([sourceTag!], requireTag: true)[0];
        TargetTag = MemoryTags.Normalize([targetTag!], requireTag: true)[0];
        if (SourceTag == TargetTag)
            throw new ArgumentException("The source and target tags must be different.", nameof(targetTag));
        if (reason is not null && (reason.Length > MemoryScopeChange.MaximumReasonLength || reason.Contains('\0')))
            throw new ArgumentException($"An audit reason must be at most {MemoryScopeChange.MaximumReasonLength} characters and cannot contain NUL.", nameof(reason));

        var description = $"Merged tag '{SourceTag}' into '{TargetTag}'.";
        AuditReason = string.IsNullOrWhiteSpace(reason) ? description : $"{description} {reason.Trim()}";
    }

    public MemoryScope Scope { get; }
    public string SourceTag { get; }
    public string TargetTag { get; }
    public string AuditReason { get; }

    public string[] ReplaceTag(string[] tags) => tags
        .Select(tag => tag == SourceTag ? TargetTag : tag)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();
}
