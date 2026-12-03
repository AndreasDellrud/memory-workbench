using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Api.Jobs;

public sealed record SemanticCuratorOptions
{
    public bool Enabled { get; init; }
    public string Provider { get; init; } = "agy";
    public string Executable { get; init; } = "/usr/bin/agy";
    public string? Model { get; init; }
    public string? Effort { get; init; } = "low";
    public int TimeoutSeconds { get; init; } = 30;
    public int MaxActiveContext { get; init; } = SemanticCuratorProtocol.MaximumActiveContext;
}

/// <summary>
/// Opt-in CLI-backed semantic curator advisor (<c>agy</c> or <c>codex</c>).
/// Always runs read-only, bounded by prompt size and timeout, and fails open to empty advice
/// so deterministic curation is never blocked by model unavailability.
/// </summary>
public sealed class CliSemanticCuratorAdvisor(
    SemanticCuratorOptions options,
    ILogger<CliSemanticCuratorAdvisor>? logger = null) : ISemanticCuratorAdvisor
{
    private const int MaximumOutputCharacters = 262_144;

    public static ISemanticCuratorAdvisor FromConfiguration(
        IConfiguration configuration,
        ILogger<CliSemanticCuratorAdvisor>? logger = null)
    {
        var section = configuration.GetSection("SemanticCurator");
        var enabled = section.GetValue<bool>("Enabled");
        if (!enabled)
            return NoOpSemanticCuratorAdvisor.Instance;

        var provider = (section["Provider"] ?? "agy").Trim().ToLowerInvariant();
        if (provider is not ("agy" or "codex"))
            provider = "agy";

        var defaultExecutable = provider == "codex" ? "/usr/bin/codex" : "/usr/bin/agy";
        var executable = string.IsNullOrWhiteSpace(section["Executable"])
            ? defaultExecutable
            : section["Executable"]!.Trim();
        var model = string.IsNullOrWhiteSpace(section["Model"]) ? null : section["Model"]!.Trim();
        var effort = string.IsNullOrWhiteSpace(section["Effort"]) ? "low" : section["Effort"]!.Trim();
        var timeoutSeconds = Math.Clamp(section.GetValue<int?>("TimeoutSeconds") ?? 30, 5, 180);
        var maxActiveContext = Math.Clamp(
            section.GetValue<int?>("MaxActiveContext") ?? SemanticCuratorProtocol.MaximumActiveContext,
            1,
            SemanticCuratorProtocol.MaximumActiveContext);

        return new CliSemanticCuratorAdvisor(
            new SemanticCuratorOptions
            {
                Enabled = true,
                Provider = provider,
                Executable = executable,
                Model = model,
                Effort = effort,
                TimeoutSeconds = timeoutSeconds,
                MaxActiveContext = maxActiveContext
            },
            logger);
    }

    public async Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync(
        string scopeKey,
        IReadOnlyList<AgentMemoryRecord> pendingRecords,
        IReadOnlyList<AgentMemoryRecord> activeRecords,
        CancellationToken cancellationToken = default)
    {
        if (!options.Enabled || pendingRecords.Count == 0 || activeRecords.Count == 0)
            return [];

        if (string.IsNullOrWhiteSpace(options.Executable) || !File.Exists(options.Executable))
        {
            logger?.LogWarning(
                "Semantic curator skipped for scope '{Scope}': executable '{Executable}' does not exist.",
                scopeKey,
                options.Executable);
            return [];
        }

        var pendingBatch = pendingRecords
            .Where(record => string.Equals(record.Project, scopeKey, StringComparison.Ordinal))
            .Where(record => record.Kind == AgentMemoryKind.Observation && record.Lifecycle == MemoryLifecycle.Pending)
            .Take(SemanticCuratorProtocol.MaximumPendingPerPrompt)
            .ToArray();

        var activeBatch = activeRecords
            .Where(record => string.Equals(record.Project, scopeKey, StringComparison.Ordinal))
            .Where(record => record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed)
            .Where(record => record.Kind is AgentMemoryKind.Observation or AgentMemoryKind.Correction)
            .OrderByDescending(record => record.SubmittedAtUtc)
            .ThenByDescending(record => record.Id, StringComparer.Ordinal)
            .Take(Math.Clamp(options.MaxActiveContext, 1, SemanticCuratorProtocol.MaximumActiveContext))
            .ToArray();

        if (pendingBatch.Length == 0 || activeBatch.Length == 0)
            return [];

        var prompt = SemanticCuratorProtocol.BuildPrompt(scopeKey, pendingBatch, activeBatch);
        var provider = options.Provider.Trim().ToLowerInvariant();
        var timeoutSeconds = Math.Clamp(options.TimeoutSeconds, 5, 180);

        try
        {
            var rawOutput = await RunProviderAsync(provider, prompt, timeoutSeconds, cancellationToken);
            var payload = provider == "agy" ? ExtractAgyResponse(rawOutput) : rawOutput;
            var allowedPendingIds = pendingBatch.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var allowedTargetIds = activeBatch.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var advisorIdentity = string.IsNullOrWhiteSpace(options.Model)
                ? $"semantic-curator:{provider}"
                : $"semantic-curator:{provider}:{options.Model}";

            return SemanticCuratorProtocol.ParseAssessments(
                payload,
                allowedPendingIds,
                allowedTargetIds,
                advisorIdentity);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(
                exception,
                "Semantic curator advisor '{Provider}' failed for scope '{Scope}'; falling back to deterministic curation.",
                provider,
                scopeKey);
            return [];
        }
    }

    public static string? ExtractAgyResponse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        string? lastJsonLine = null;
        using var reader = new StringReader(stdout);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.StartsWith('{') && line.EndsWith('}'))
                lastJsonLine = line;
        }

        if (lastJsonLine is null)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(lastJsonLine);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String
                || !string.Equals(status.GetString(), "SUCCESS", StringComparison.Ordinal))
            {
                return null;
            }

            if (!root.TryGetProperty("response", out var response)
                || response.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return response.GetString()?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<string> RunProviderAsync(
        string provider,
        string prompt,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(options.Executable)
        {
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        string? stdinPayload = null;
        if (provider == "codex")
        {
            startInfo.ArgumentList.Add("exec");
            startInfo.ArgumentList.Add("--sandbox");
            startInfo.ArgumentList.Add("read-only");
            startInfo.ArgumentList.Add("--color");
            startInfo.ArgumentList.Add("never");
            if (!string.IsNullOrWhiteSpace(options.Model))
            {
                startInfo.ArgumentList.Add("-m");
                startInfo.ArgumentList.Add(options.Model);
            }
            stdinPayload = prompt;
        }
        else
        {
            startInfo.ArgumentList.Add("--output-format");
            startInfo.ArgumentList.Add("json");
            startInfo.ArgumentList.Add("--disable-slash-commands");
            startInfo.ArgumentList.Add("--sandbox");
            startInfo.ArgumentList.Add("--mode");
            startInfo.ArgumentList.Add("plan");
            startInfo.ArgumentList.Add("--print-timeout");
            startInfo.ArgumentList.Add($"{timeoutSeconds}s");
            if (!string.IsNullOrWhiteSpace(options.Model))
            {
                startInfo.ArgumentList.Add("--model");
                startInfo.ArgumentList.Add(options.Model);
            }
            if (!string.IsNullOrWhiteSpace(options.Effort))
            {
                startInfo.ArgumentList.Add("--effort");
                startInfo.ArgumentList.Add(options.Effort);
            }
            startInfo.ArgumentList.Add("--json-schema");
            startInfo.ArgumentList.Add(SemanticCuratorProtocol.OutputJsonSchema);
            startInfo.ArgumentList.Add($"-p={prompt}");
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start semantic curator executable '{options.Executable}'.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            if (stdinPayload is not null)
                await process.StandardInput.WriteAsync(stdinPayload.AsMemory(), timeoutCts.Token);
            process.StandardInput.Close();

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaximumOutputCharacters, timeoutCts.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, 16_384, timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Semantic curator provider '{provider}' exited with code {process.ExitCode}: {stderr.Trim()}");
            }

            return stdout;
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                break;

            var remaining = maxCharacters - sb.Length;
            if (remaining > 0)
                sb.Append(buffer, 0, Math.Min(read, remaining));
        }

        return sb.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore best-effort cleanup errors.
        }
    }
}
