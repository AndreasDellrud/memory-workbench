using System.Text.Json.Serialization;

namespace MemoryWorkbench.Core;

[JsonConverter(typeof(JsonStringEnumConverter<MemoryScopeKind>))]
public enum MemoryScopeKind
{
    Project,
    Owner
}

public sealed record MemoryScope(MemoryScopeKind Kind, string Key, string? OwnerId = null)
{
    public const int MaximumScopeLength = 4096;
    public const int MaximumOwnerIdLength = 128;
    public const string OwnerPrefix = "owner:";
    public const string PersonalScopeKey = "personal";
    private const string PersonalPrefix = "personal:";

    public static MemoryScope Personal { get; } = new(MemoryScopeKind.Owner, PersonalScopeKey, null);

    public static MemoryScope ForOwner(string ownerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var trimmed = ownerId.Trim();
        if (!IsValidOwnerId(trimmed))
        {
            throw new ArgumentException(
                $"Owner scope identifier must be 1 to {MaximumOwnerIdLength} ASCII letters, digits, '.', '_', or '-' characters and cannot be '.' or '..'.",
                nameof(ownerId));
        }

        return new MemoryScope(MemoryScopeKind.Owner, $"{OwnerPrefix}{trimmed}", trimmed);
    }

    public static MemoryScope ForProject(string project) => Parse(project, MemoryScopeKind.Project);

    public static MemoryScope Parse(string? scope, MemoryScopeKind? expectedKind = null)
    {
        if (!TryParse(scope, expectedKind, out var parsed, out var error))
        {
            throw new ArgumentException(error, nameof(scope));
        }

        return parsed!;
    }

    public static MemoryScope ParseExact(string? scope, MemoryScopeKind? expectedKind = null)
    {
        if (string.IsNullOrWhiteSpace(scope) || !string.Equals(scope, scope.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "An exact project or owner/personal scope without leading or trailing whitespace is required.",
                nameof(scope));
        }

        return Parse(scope, expectedKind);
    }

    public static bool TryParse(string? scope, out MemoryScope? parsed, out string? error) =>
        TryParse(scope, null, out parsed, out error);

    public static bool TryParse(
        string? scope,
        MemoryScopeKind? expectedKind,
        out MemoryScope? parsed,
        out string? error)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > MaximumScopeLength)
        {
            error = "An exact project or owner/personal scope is required.";
            return false;
        }

        var trimmed = scope.Trim();
        if (trimmed.Equals(PersonalScopeKey, StringComparison.OrdinalIgnoreCase))
        {
            if (!trimmed.Equals(PersonalScopeKey, StringComparison.Ordinal))
            {
                error = "Personal scope must use exact lowercase 'personal' without case folding.";
                return false;
            }

            parsed = Personal;
        }
        else if (trimmed.StartsWith(PersonalPrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "Owner/personal scopes must use exact 'personal' or 'owner:<exact-owner-id>'.";
            return false;
        }
        else if (trimmed.StartsWith(OwnerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!trimmed.StartsWith(OwnerPrefix, StringComparison.Ordinal))
            {
                error = "Owner scopes must use the exact lowercase 'owner:' prefix.";
                return false;
            }

            var ownerId = trimmed[OwnerPrefix.Length..];
            if (!IsValidOwnerId(ownerId))
            {
                error = $"Owner scope identifier must be 1 to {MaximumOwnerIdLength} ASCII letters, digits, '.', '_', or '-' characters and cannot be '.' or '..'.";
                return false;
            }

            parsed = new MemoryScope(MemoryScopeKind.Owner, trimmed, ownerId);
        }
        else
        {
            parsed = new MemoryScope(MemoryScopeKind.Project, trimmed, null);
        }

        if (expectedKind is { } required && parsed.Kind != required)
        {
            parsed = null;
            error = "The requested scope does not match the declared scopeKind.";
            return false;
        }

        error = null;
        return true;
    }

    public static MemoryScopeKind Classify(string? scope) =>
        TryParse(scope, null, out var parsed, out _) ? parsed!.Kind : MemoryScopeKind.Project;

    public static bool TryParseOptionalKind(string? value, out MemoryScopeKind? kind, out string? error)
    {
        if (value is null)
        {
            kind = null;
            error = null;
            return true;
        }

        if (string.Equals(value, nameof(MemoryScopeKind.Project), StringComparison.Ordinal))
        {
            kind = MemoryScopeKind.Project;
            error = null;
            return true;
        }

        if (string.Equals(value, nameof(MemoryScopeKind.Owner), StringComparison.Ordinal))
        {
            kind = MemoryScopeKind.Owner;
            error = null;
            return true;
        }

        kind = null;
        error = "scopeKind must be exact 'Project' or 'Owner' when supplied.";
        return false;
    }

    public static MemoryScopeKind? ParseOptionalKind(string? value)
    {
        if (!TryParseOptionalKind(value, out var kind, out var error))
        {
            throw new ArgumentException(error, nameof(value));
        }

        return kind;
    }

    private static bool IsValidOwnerId(string ownerId)
    {
        if (ownerId.Length is < 1 or > MaximumOwnerIdLength
            || ownerId is "." or "..")
        {
            return false;
        }

        foreach (var ch in ownerId)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
