using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Api.Jobs;

public sealed record SemanticCuratorOptions
{
    public const string DefaultAllowedProviders = "agy,codex";

    public bool Enabled { get; init; }
    public string Provider { get; init; } = "agy";
    public string AllowedProviders { get; init; } = DefaultAllowedProviders;
    public string? Executable { get; init; }
    internal bool? TagsOnly { get; init; }
    internal string? CodexAuthFile { get; init; }
    public string? ClaudePublicModels { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; } = "low";
    public int TimeoutSeconds { get; init; } = 30;
    public int MaxActiveContext { get; init; } = SemanticCuratorProtocol.MaximumActiveContext;

    internal SemanticCuratorStatus GetStatus()
    {
        var provider = Provider.Trim().ToLowerInvariant();
        var allowed = AllowedProviders.ToLowerInvariant()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsKnownProvider)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var known = IsKnownProvider(provider);
        var reason = !Enabled ? "Disabled by configuration."
            : !known ? "Unknown semantic curator provider."
            : !allowed.Contains(provider, StringComparer.Ordinal) ? "Provider is outside this machine's allowlist."
            : provider == "claude" && !string.IsNullOrEmpty(Model)
                && !ClaudeAdvisorProcess.Catalog(ClaudePublicModels).Listed(Model) ? "Claude model is outside this role's catalog."
            : null;
        return new(Enabled, reason is null, known ? provider : null, allowed, reason);
    }

    private static bool IsKnownProvider(string provider) => provider is "agy" or "codex" or "copilot" or "claude";
}

public sealed record SemanticCuratorStatus(
    bool Enabled, bool Active, string? Provider, IReadOnlyList<string> AllowedProviders, string? Reason);

/// <summary>
/// Opt-in CLI-backed semantic curator advisor.
/// Always runs read-only, bounded by prompt size and timeout, and fails open to empty advice
/// so deterministic curation is never blocked by model unavailability.
/// </summary>
public sealed class CliSemanticCuratorAdvisor(
    SemanticCuratorOptions options,
    ILogger<CliSemanticCuratorAdvisor>? logger = null) : ISemanticCuratorAdvisor
{
    private const int MaximumOutputCharacters = 262_144;
    private readonly SemanticCuratorStatus selection = options.GetStatus();
    internal Action? OnAttempt { get; init; }
    internal Action? OnQuota { get; init; }

    public static ISemanticCuratorAdvisor FromConfiguration(
        IConfiguration configuration,
        ILogger<CliSemanticCuratorAdvisor>? logger = null) =>
        FromConfiguration(configuration, out _, logger);

    public static ISemanticCuratorAdvisor FromConfiguration(
        IConfiguration configuration,
        out SemanticCuratorStatus status,
        ILogger<CliSemanticCuratorAdvisor>? logger = null)
    {
        var options = ReadOptions(configuration);
        status = options.GetStatus();
        if (!status.Active)
        {
            if (status.Enabled)
                logger?.LogWarning("Semantic curator inactive: {Reason}", status.Reason);
            return NoOpSemanticCuratorAdvisor.Instance;
        }

        return new CliSemanticCuratorAdvisor(options, logger);
    }

    internal static SemanticCuratorOptions ReadOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("SemanticCurator");
        var options = new SemanticCuratorOptions
        {
            Enabled = section.GetValue<bool>("Enabled"),
            Provider = section["Provider"] ?? "agy",
            AllowedProviders = string.Join(',', ProviderPolicy.ReadAllowed(section, SemanticCuratorOptions.DefaultAllowedProviders))
        };
        return options with
        {
            CodexAuthFile = section["CodexAuthFile"],
            Executable = section["Executable"]?.Trim(),
            ClaudePublicModels = section["ClaudePublicModels"],
            Model = section["Model"]?.Trim(),
            Effort = string.IsNullOrWhiteSpace(section["Effort"]) ? "low" : section["Effort"]!.Trim(),
            TimeoutSeconds = int.TryParse(section["TimeoutSeconds"], out var seconds) ? seconds : 30,
            MaxActiveContext = int.TryParse(section["MaxActiveContext"], out var maximum) ? maximum : SemanticCuratorProtocol.MaximumActiveContext
        };
    }

    public async Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync(
        string scopeKey,
        IReadOnlyList<AgentMemoryRecord> pendingRecords,
        IReadOnlyList<AgentMemoryRecord> activeRecords,
        CancellationToken cancellationToken = default)
        => (await AdviseAsync(scopeKey, MaintenanceRole.Curator, pendingRecords, activeRecords, [], cancellationToken))
            .Assessments;

    public async Task<SemanticCuratorAdvice> AdviseAsync(
        string scopeKey,
        MaintenanceRole role,
        IReadOnlyList<AgentMemoryRecord> candidates,
        IReadOnlyList<AgentMemoryRecord> activeRecords,
        IReadOnlyList<SemanticCuratorTagFrequency> scopeTags,
        CancellationToken cancellationToken = default)
    {
        if (!selection.Active || candidates.Count == 0 || role is not (MaintenanceRole.Curator or MaintenanceRole.TagBackfill))
            return SemanticCuratorAdvice.Empty with { Response = CuratorResponse.NotAttempted };

        var provider = selection.Provider!;
        var executable = string.IsNullOrWhiteSpace(options.Executable)
            ? ProviderRuntime.DefaultExecutable(provider)
            : options.Executable;
        if (!ProviderRuntime.Installed(executable))
        {
            logger?.LogWarning(
                "Semantic curator advisor '{Provider}' skipped because its executable does not exist.",
                provider);
            return SemanticCuratorAdvice.Empty with { Response = CuratorResponse.NotAttempted };
        }

        var candidateBatch = candidates
            .Where(record => string.Equals(record.Project, scopeKey, StringComparison.Ordinal))
            .Where(record => record.Kind == AgentMemoryKind.Observation && record.Authority != MemoryAuthority.OwnerCorrection)
            .Where(record => role == MaintenanceRole.Curator
                ? record.Lifecycle == MemoryLifecycle.Pending
                : record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed && record.Tags.Length == 0)
            .Take(SemanticCuratorProtocol.MaximumPendingPerPrompt)
            .ToArray();

        var activeBatch = (role == MaintenanceRole.Curator ? activeRecords : [])
            .Where(record => string.Equals(record.Project, scopeKey, StringComparison.Ordinal))
            .Where(record => record.Lifecycle is MemoryLifecycle.Active or MemoryLifecycle.Disputed)
            .Where(record => record.Kind is AgentMemoryKind.Observation or AgentMemoryKind.Correction)
            .OrderByDescending(record => record.SubmittedAtUtc)
            .ThenByDescending(record => record.Id, StringComparer.Ordinal)
            .Take(Math.Clamp(options.MaxActiveContext, 1, SemanticCuratorProtocol.MaximumActiveContext))
            .ToArray();

        if (candidateBatch.Length == 0 || (activeBatch.Length == 0 && candidateBatch.All(record => record.Tags.Length > 0)))
            return SemanticCuratorAdvice.Empty with { Response = CuratorResponse.NotAttempted };

        var prompt = SemanticCuratorProtocol.BuildPrompt(scopeKey, candidateBatch, activeBatch, scopeTags, role, options.TagsOnly);
        var timeoutSeconds = Math.Clamp(options.TimeoutSeconds, 5, 180);

        try
        {
            var startInfo = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true
            };
            var rawOutput = provider switch
            {
                "claude" => await ClaudeAdvisorProcess.CurateAsync(startInfo, options.Model, prompt, timeoutSeconds,
                    cancellationToken, OnAttempt, OnQuota),
                "copilot" => await RunCopilotAsync(startInfo, prompt, timeoutSeconds, cancellationToken),
                _ => await RunProviderAsync(startInfo, provider, prompt, timeoutSeconds, cancellationToken)
            };
            var payload = provider switch
            {
                "agy" => ExtractAgyResponse(rawOutput),
                "copilot" => ExtractCopilotResponse(rawOutput),
                _ => rawOutput
            };
            var allowedPendingIds = candidateBatch.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var allowedTagIds = candidateBatch.Where(record => record.Tags.Length == 0)
                .Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var allowedTargetIds = activeBatch.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var model = CodexAdvisorProcess.EffectiveModel(provider, options.Model, options.CodexAuthFile);
            var advisorIdentity = string.IsNullOrWhiteSpace(model)
                ? $"semantic-curator:{provider}"
                : $"semantic-curator:{provider}:{model}";

            if (role == MaintenanceRole.TagBackfill || options.TagsOnly == true)
                return SemanticCuratorProtocol.ParseTagResponse(payload, allowedTagIds, advisorIdentity);

            return new SemanticCuratorAdvice(
                SemanticCuratorProtocol.ParseAssessments(payload, allowedPendingIds, allowedTargetIds, advisorIdentity),
                SemanticCuratorProtocol.ParseTagProposals(payload, allowedTagIds, advisorIdentity));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(
                "Semantic curator advisor '{Provider}' failed ({Failure}); falling back to deterministic curation.",
                provider,
                exception.GetType().Name);
            return SemanticCuratorAdvice.Empty with { Response = CuratorResponse.ProviderFailure };
        }
    }

    private static string? ExtractCopilotResponse(string stdout)
    {
        // Only a complete assistant turn is advice. Ignore deltas, tool payloads and session metadata.
        string? content = null;
        using var reader = new StringReader(stdout);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var type)
                    || type.ValueKind != JsonValueKind.String)
                    continue;

                // A later partial turn supersedes the last complete message, even on exit 0.
                if (type.ValueEquals("assistant.message_delta") || type.ValueEquals("assistant.turn_start"))
                    content = null;
                if (!type.ValueEquals("assistant.message"))
                    continue;

                content = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("content", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                // A truncated final event must never promote an earlier assistant turn.
                content = null;
            }
        }
        return content;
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

    private async Task<string> RunCopilotAsync(
        ProcessStartInfo startInfo,
        string prompt,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("mwb-copilot-");
        try
        {
            startInfo.WorkingDirectory = directory.FullName;
            ProviderRuntime.ConfigureCopilot(startInfo);

            // Restrict the tool list to the one tool this invocation explicitly disables.
            foreach (var argument in new[]
            {
                "--available-tools=ask_user", "--no-ask-user", "--no-bash-env", "--disable-builtin-mcps",
                "--no-custom-instructions", "--no-auto-update", "--sync-session=off",
                "--log-level=none", "--silent", "--stream=off", "--output-format=json"
            })
                startInfo.ArgumentList.Add(argument);

            if (!string.IsNullOrWhiteSpace(options.Model))
                startInfo.ArgumentList.Add($"--model={options.Model}");

            // Copilot recognizes @path as an attachment. Pass text over stdin and escape @ in the data.
            const string escapedAtSign = "\\u0040";
            var stdinPayload = $"Interpret {escapedAtSign} in the following text as an at sign.\n"
                + prompt.Replace("@", escapedAtSign, StringComparison.Ordinal);
            return await RunProcessAsync(startInfo, stdinPayload, timeoutSeconds, cancellationToken);
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (IOException)
            {
                logger?.LogWarning("Could not remove temporary Copilot curator state.");
            }
            catch (UnauthorizedAccessException)
            {
                logger?.LogWarning("Could not remove temporary Copilot curator state.");
            }
        }
    }

    private async Task<string> RunProviderAsync(
        ProcessStartInfo startInfo,
        string provider,
        string prompt,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (provider == "codex")
        {
            var directory = Directory.CreateTempSubdirectory("mwb-codex-curator-");
            try
            {
                startInfo.WorkingDirectory = directory.FullName;
                CodexAdvisorProcess.Configure(startInfo, options.Model, options.CodexAuthFile);
                return await RunProcessAsync(startInfo, prompt, timeoutSeconds, cancellationToken);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
        else
        {
            startInfo.ArgumentList.Add("--output-format");
            startInfo.ArgumentList.Add("json");
            // As in verification, --disable-slash-commands would turn off plan mode.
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

        var isolated = Directory.CreateTempSubdirectory("mwb-agy-curator-");
        try
        {
            startInfo.WorkingDirectory = isolated.FullName;
            ProviderRuntime.ConfigureAgy(startInfo);
            return await RunProcessAsync(startInfo, null, timeoutSeconds, cancellationToken);
        }
        finally
        {
            try { isolated.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<string> RunProcessAsync(
        ProcessStartInfo startInfo, string? stdinPayload, int timeoutSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && !ProviderRuntime.FitsWindowsCommandLine(startInfo))
            throw new InvalidOperationException("Advisor command line exceeds Windows limits.");
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start semantic curator executable.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var killOnCancellation = timeoutCts.Token.Register(() => TryKill(process));
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            OnAttempt?.Invoke();
            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaximumOutputCharacters, timeoutCts.Token);
            var quotaFailure = VerificationProcess.ReadQuotaFailureAsync(process.StandardError.BaseStream,
                OnQuota is null ? null : selection.Provider, timeoutCts.Token);
            var sent = VerificationProcess.TryWritePromptAsync(process.StandardInput, stdinPayload, timeoutCts.Token);
            await Task.WhenAll(stdoutTask, quotaFailure, sent, process.WaitForExitAsync(timeoutCts.Token))
                .WaitAsync(timeoutCts.Token);
            timeoutCts.Token.ThrowIfCancellationRequested();

            var output = await stdoutTask;
            if (process.ExitCode != 0)
            {
                if (output is not null && await quotaFailure)
                    OnQuota?.Invoke();
                throw new InvalidOperationException(
                    $"Semantic curator exited with code {process.ExitCode}.");
            }

            if (!await sent)
                throw new IOException("Could not send the semantic curator prompt.");
            return output ?? string.Empty;
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }

    private static async Task<string?> ReadBoundedAsync(
        StreamReader reader,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var exceededLimit = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                break;

            var remaining = maxCharacters - sb.Length;
            if (read > remaining)
                exceededLimit = true;
            if (remaining > 0)
                sb.Append(buffer, 0, Math.Min(read, remaining));
        }

        return exceededLimit ? null : sb.ToString();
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
