using System.Security.Cryptography;
using System.Text;

namespace MemoryWorkbench.Core;

public static class MemoryMaintenanceAttempt
{
    public const int MaximumAttemptIdLength = 256;

    public static string Key(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        var normalized = attemptId.Trim();
        if (normalized.Length > MaximumAttemptIdLength)
        {
            throw new ArgumentException(
                $"Maintenance attempt ids must be at most {MaximumAttemptIdLength} characters.",
                nameof(attemptId));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
