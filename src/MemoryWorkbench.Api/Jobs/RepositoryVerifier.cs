using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Api.Jobs;

public sealed record RepositoryVerifierStatus(bool Enabled, bool Active, string? Provider, int MappedScopeCount);

public sealed class RepositoryVerifier(IConfiguration configuration, TimeProvider? timeProvider = null)
{
    internal ProviderRoute<CliRepositoryVerificationAdvisor>? Route { get; init; }
    internal const string SourceType = "git";
    private const string PolicyVersion = "repository-verifier/v1";
    private const int BatchSize = 8;

    internal bool UseConfiguredAdvisor { get; init; } = true;
    internal static int MappedScopeCount(IConfiguration configuration) =>
        configuration.GetSection("Verifier:ScopeRepositories").AsEnumerable(makePathsRelative: true).Count(section =>
            !string.IsNullOrWhiteSpace(section.Value) && MemoryScope.TryParse(section.Key,
                MemoryScopeKind.Project, out _, out _));

    public RepositoryVerifierStatus Status
    {
        get
        {
            var advisor = new CliRepositoryVerificationAdvisor(configuration.GetSection("Verifier"));
            var enabled = bool.TryParse(configuration["Verifier:Enabled"], out var value) && value;
            return new(enabled, enabled && advisor.Available, advisor.Provider,
                MappedScopeCount(configuration));
        }
    }

    public async Task<IReadOnlyList<TrustedVerificationExamination>> ExamineAsync(
        string scope, IReadOnlyList<AgentMemoryRecord> candidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60), timeProvider ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        if (!MemoryScope.TryParse(scope, MemoryScopeKind.Project, out var parsed, out _) || parsed!.Key != scope)
            return [];
        var repositories = configuration.GetSection("Verifier:ScopeRepositories");
        var repositoryPath = repositories.AsEnumerable()
            .FirstOrDefault(entry => string.Equals(entry.Key, $"{repositories.Path}:{scope}", StringComparison.Ordinal)).Value;
        var advisor = bool.TryParse(configuration["Verifier:Enabled"], out var enabled) && enabled
            ? Route ?? (UseConfiguredAdvisor ? new ProviderRoute<CliRepositoryVerificationAdvisor>(_ => new(configuration.GetSection("Verifier")), null) : null)
            : null;

        var results = new List<TrustedVerificationExamination>();
        RepositorySnapshot? snapshot = null;
        try
        {
            snapshot = await RepositorySnapshot.OpenAsync(repositoryPath, token);
        }
        catch (Exception exception) when (IsUnavailable(exception, cancellationToken))
        {
            // A missing or unreadable snapshot cannot establish a verdict.
        }

        if (snapshot is null)
            return [];

        foreach (var batch in candidates.Where(candidate => candidate.Project == scope
            && candidate.Authority != MemoryAuthority.OwnerCorrection).Chunk(BatchSize))
        {
            if (token.IsCancellationRequested)
                break;
            var pending = new List<(int Index, RepositoryVerificationInput Input)>();
            foreach (var candidate in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (token.IsCancellationRequested)
                    break;
                var result = Result(candidate, "No usable evidence was found at the repository snapshot.");
                try
                {
                    var input = await snapshot.ReadAsync(candidate, token);
                    if (input is not null && advisor is not null && candidate.Text.Length <= 4_096)
                        pending.Add((results.Count, input));
                }
                catch (MissingRepositoryPath missing)
                {
                    result = Result(candidate, $"Path '{missing.Path}' is absent from repository HEAD {missing.Head}.") with
                    {
                        Status = VerificationExaminationStatus.Examined,
                        Outcome = VerificationOutcome.Stale,
                        ArtifactSha256 = TrustedVerificationIdentity.ClaimContentSha256(missing.Head + "\n" + missing.Path),
                        Evidence = new MemoryEvidence { SourceType = SourceType, SourceId = missing.Head, Locator = missing.Path }
                    };
                }
                catch (UnreachableRepositoryCommit)
                {
                    result = Result(candidate, "The cited commit could not be established as an ancestor of repository HEAD.");
                }
                catch (Exception exception) when (IsUnavailable(exception, cancellationToken))
                {
                    // Keep this claim unavailable and continue examining the batch.
                }
                results.Add(result);
            }

            if (advisor is null || pending.Count == 0 || token.IsCancellationRequested)
                continue;

            var inputs = pending.Select(item => item.Input).ToArray();
            var verdicts = await advisor.RunAsync(cli => cli.AdviseAsync(inputs, token, cancellationToken), token);
            foreach (var (index, input) in pending)
            {
                if (verdicts.TryGetValue(input.Candidate.Id, out var verdict))
                {
                    results[index] = Examined(input.Candidate, input, verdict.FirstLine, verdict.LastLine, verdict.Outcome,
                        advisor.Current.Identity, verdict.Rationale);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    internal static bool IsUnavailable(Exception exception, CancellationToken callerToken) =>
        exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or ArgumentException or InvalidOperationException or NotSupportedException
        || exception is OperationCanceledException && !callerToken.IsCancellationRequested;

    private static TrustedVerificationExamination Result(AgentMemoryRecord candidate, string explanation) => new()
    {
        ReportMemoryId = candidate.Id,
        TargetMemoryId = candidate.Id,
        Status = VerificationExaminationStatus.Unavailable,
        VerifierIdentity = "repository-verifier:git",
        Evidence = candidate.Evidence,
        ArtifactSha256 = string.Empty,
        TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256(candidate.Text),
        VerifierPolicyVersion = PolicyVersion,
        ExaminedAtUtc = DateTimeOffset.UtcNow,
        Explanation = explanation
    };

    private static TrustedVerificationExamination Examined(
        AgentMemoryRecord candidate, RepositoryVerificationInput input, int firstLine, int lastLine,
        VerificationOutcome outcome, string identity, string explanation) =>
        Result(candidate, explanation) with
        {
            Status = VerificationExaminationStatus.Examined,
            Outcome = outcome,
            VerifierIdentity = identity,
            ArtifactSha256 = input.Sha256,
            Evidence = new MemoryEvidence
            {
                SourceType = SourceType,
                SourceId = input.Commit,
                Locator = $"{input.Path}#L{firstLine}-L{lastLine}",
                Sha256 = input.Sha256
            },
            Explanation = $"{explanation} Git {input.Commit}, {input.Path}#L{firstLine}-L{lastLine}."
        };
}

internal sealed record RepositoryVerificationInput(
    AgentMemoryRecord Candidate, string Commit, string Path, string Sha256, int FirstLine, string[] Lines)
{
    public int LastLine => FirstLine + Lines.Length - 1;
    public string? CitedCommit { get; init; }
    public string[]? CitedLines { get; init; }
}

internal sealed class MissingRepositoryPath(string path, string head) : Exception
{
    public string Path { get; } = path;
    public string Head { get; } = head;
}

internal sealed class UnreachableRepositoryCommit : Exception;

internal sealed partial class RepositorySnapshot(string gitDirectory, string commit)
{
    private const int MaximumBlobBytes = 128 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [GeneratedRegex(@"\A(?<path>[a-zA-Z0-9._ /@+(),=-]+)(?:#L(?<first>[1-9][0-9]*)(?:-L(?<last>[1-9][0-9]*))?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocatorPattern();

    internal static async Task<RepositorySnapshot?> OpenAsync(string? repositoryPath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Path.IsPathFullyQualified(repositoryPath)
            || repositoryPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "." or ".."))
            return null;

        var root = new DirectoryInfo(Path.GetFullPath(repositoryPath));
        for (var directory = root; directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || IsLink(directory))
                return null;
        }

        var gitDirectory = Path.Combine(root.FullName, ".git");
        if (!IsUnlinkedGitMetadata(new DirectoryInfo(gitDirectory), token))
            return null;

        var output = await GitAsync(gitDirectory, 128, token, "rev-parse", "--verify", "HEAD^{commit}");
        var commit = output is null ? null : StrictUtf8.GetString(output).TrimEnd('\n');
        return IsObjectId(commit) ? new RepositorySnapshot(gitDirectory, commit!) : null;
    }

    private static bool IsLink(FileSystemInfo entry) =>
        entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool IsUnlinkedGitMetadata(DirectoryInfo root, CancellationToken token)
    {
        if (!root.Exists || IsLink(root))
            return false;

        // Git may follow refs and object alternates outside an otherwise unlinked checkout.
        var directories = new Stack<DirectoryInfo>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var name = OperatingSystem.IsWindows() ? entry.Name.ToLowerInvariant() : entry.Name;
                if (IsLink(entry) || name is "commondir" or "alternates" or "http-alternates")
                    return false;
                if (entry is DirectoryInfo child && (directory != root || name is "objects" or "refs" or "reftable"))
                    directories.Push(child);
            }
        }
        return true;
    }

    internal async Task<RepositoryVerificationInput?> ReadAsync(AgentMemoryRecord candidate, CancellationToken token)
    {
        var locator = candidate.Evidence.Locator;
        if (candidate.Evidence.SourceType is not (RepositoryVerifier.SourceType or "repository" or "file") || locator.Length > 1024)
            return null;

        var match = LocatorPattern().Match(locator);
        if (!match.Success)
            return null;
        var path = match.Groups["path"].Value;
        var segments = path.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment != segment.Trim()
            || segment is "." or ".." || segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return null;

        var worktreePath = Path.GetDirectoryName(gitDirectory)!;
        foreach (var segment in segments)
        {
            worktreePath = Path.Combine(worktreePath, segment);
            var entry = new FileInfo(worktreePath);
            if (entry.LinkTarget is not null || (OperatingSystem.IsWindows() && entry.Attributes != (FileAttributes)(-1)
                && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                return null;
        }

        var sourceId = candidate.Evidence.SourceId;
        string? citedCommit = null;
        if (sourceId.Length is >= 7 and <= 64 && sourceId.All(char.IsAsciiHexDigit))
        {
            var resolved = await GitAsync(gitDirectory, 128, token, "rev-parse", "--verify", "--end-of-options", $"{sourceId}^{{commit}}");
            citedCommit = resolved is null ? null : StrictUtf8.GetString(resolved).TrimEnd('\n');
            if (!IsObjectId(citedCommit) || !citedCommit!.StartsWith(sourceId, StringComparison.OrdinalIgnoreCase)
                || await GitAsync(gitDirectory, 128, token, "merge-base", "--is-ancestor", citedCommit, commit) is null)
                throw new UnreachableRepositoryCommit();
        }

        var firstLine = ReadLineNumber(match.Groups["first"], 1);
        int? lastLine = match.Groups["first"].Success ? ReadLineNumber(match.Groups["last"], firstLine) : null;
        if (firstLine < 1 || lastLine < firstLine)
            return null;

        var (blob, missing) = await FindBlobAsync(commit, segments, token);
        if (blob is null)
        {
            if (missing)
                throw new MissingRepositoryPath(path, commit);
            return null;
        }

        var current = await ReadExcerptAsync(blob, firstLine, lastLine, token);
        if (current is null)
            return null;

        var input = new RepositoryVerificationInput(candidate, commit, path, current.Value.Hash, firstLine, current.Value.Lines);
        if (citedCommit is null || citedCommit == commit)
            return input;

        var previous = await FindBlobAsync(citedCommit, segments, token);
        if (previous.Blob is null)
            return null;
        var historical = previous.Blob == blob ? current : await ReadExcerptAsync(previous.Blob, firstLine, lastLine, token);
        return historical is null ? null : input with { CitedCommit = citedCommit, CitedLines = historical.Value.Lines };
    }

    private async Task<(string Hash, string[] Lines)?> ReadExcerptAsync(
        string blob, int firstLine, int? lastLine, CancellationToken token)
    {
        var bytes = await GitAsync(gitDirectory, MaximumBlobBytes, token, "cat-file", "blob", blob);
        if (bytes is null || bytes.Length == 0 || bytes.Contains((byte)0))
            return null;

        var lines = StrictUtf8.GetString(bytes).Split('\n');
        if (lines[^1].Length == 0)
            lines = lines[..^1];

        lastLine ??= lines.Length;
        if (lastLine > lines.Length)
            return null;

        // Truncate at a whole-line boundary so the advisor can only cite lines actually supplied.
        var end = firstLine - 1;
        var characters = 0;
        while (end < lastLine && characters + lines[end].Length + 1 <= 4_096)
            characters += lines[end++].Length + 1;
        if (end < firstLine)
            return null;
        var excerpt = lines[(firstLine - 1)..end];
        return (Convert.ToHexStringLower(SHA256.HashData(bytes)), excerpt);
    }

    private async Task<(string? Blob, bool Missing)> FindBlobAsync(string revision, string[] segments, CancellationToken token)
    {
        var tree = revision;
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            var output = await GitAsync(gitDirectory, 2048, token, "ls-tree", "-z", tree, "--", segment);
            if (output is null)
                return (null, false);
            if (output.Length == 0)
                return (null, true);

            var entry = StrictUtf8.GetString(output);
            var tab = entry.IndexOf('\t');
            if (tab < 0 || entry[(tab + 1)..] != segment + "\0")
                return (null, false);
            var metadata = entry[..tab].Split(' ');
            if (metadata.Length != 3 || !IsObjectId(metadata[2]))
                return (null, false);
            var regularFile = metadata[0] is "100644" or "100755";
            if (index < segments.Length - 1 && metadata[0] != "040000")
                return (null, regularFile);
            if (index == segments.Length - 1 && !regularFile)
                return (null, false);
            tree = metadata[2];
        }

        return (tree, false);
    }

    private static int ReadLineNumber(Group group, int fallback) =>
        !group.Success ? fallback : int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : 0;

    private static bool IsObjectId(string? value) =>
        value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    private static Task<byte[]?> GitAsync(string gitDirectory, int maxBytes, CancellationToken token, params string[] arguments)
    {
        var git = ProviderRuntime.DefaultExecutable("git");
        if (git.Length == 0)
            return Task.FromResult<byte[]?>(null);
        var startInfo = VerificationProcess.Create(git, Path.GetPathRoot(gitDirectory)!);
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        startInfo.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["GIT_ALLOW_PROTOCOL"] = string.Empty;
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        startInfo.ArgumentList.Add($"--git-dir={gitDirectory}");
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return VerificationProcess.RunAsync(startInfo, maxBytes, null, token);
    }
}

internal static class VerificationProcess
{
    private const int MaximumDiagnosticBytes = 8 * 1024;

    internal static ProcessStartInfo Create(string executable, string workingDirectory)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        ProviderRuntime.ResetEnvironment(info);
        return info;
    }

    internal static async Task<byte[]?> RunAsync(ProcessStartInfo info, int maxBytes, string? prompt,
        CancellationToken token, string? provider = null, Action? onAttempt = null, Action? onQuota = null)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start verifier process.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var killOnCancellation = stop.Token.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process may already have exited.
            }
        });

        try
        {
            onAttempt?.Invoke();
            var stdout = ReadAsync();
            var quotaFailure = ReadQuotaFailureAsync(process.StandardError.BaseStream,
                onQuota is null ? null : provider, stop.Token);
            var sent = TryWritePromptAsync(process.StandardInput, prompt, stop.Token);
            await Task.WhenAll(stdout, quotaFailure, sent, process.WaitForExitAsync(stop.Token)).WaitAsync(token);
            stop.Token.ThrowIfCancellationRequested();
            if (process.ExitCode == 0)
                return await sent ? await stdout : null;
            if (await quotaFailure && (provider != "claude" || await stdout is { Length: 0 }))
                onQuota?.Invoke();
            return null;
        }
        catch
        {
            stop.Cancel();
            throw;
        }

        async Task<byte[]?> ReadAsync()
        {
            using var output = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var count = await process.StandardOutput.BaseStream.ReadAsync(buffer, stop.Token);
                if (count == 0)
                    return output.ToArray();
                if (output.Length + count > maxBytes)
                {
                    stop.Cancel();
                    throw new IOException("Verifier process exceeded its output limit.");
                }
                output.Write(buffer, 0, count);
            }
        }
    }

    internal static async Task<bool> TryWritePromptAsync(StreamWriter input, string? prompt, CancellationToken token)
    {
        try
        {
            if (prompt is not null)
            {
                await input.WriteAsync(prompt.AsMemory(), token);
                await input.FlushAsync(token);
            }
            await input.DisposeAsync();
            return true;
        }
        catch (IOException)
        {
            // A provider can exit with its own diagnostic before it finishes reading the prompt.
            return false;
        }
    }

    internal static async Task<bool> ReadQuotaFailureAsync(Stream stderr, string? provider, CancellationToken token)
    {
        if (provider is null)
        {
            await stderr.CopyToAsync(Stream.Null, token);
            return false;
        }

        var buffer = new byte[MaximumDiagnosticBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stderr.ReadAsync(buffer.AsMemory(length), token);
            if (read == 0)
                return IsQuotaDiagnostic(provider, Encoding.UTF8.GetString(buffer, 0, length).Trim());
            length += read;
        }

        // An oversized diagnostic is ambiguous. Drain the pipe so the process can still exit.
        await stderr.CopyToAsync(Stream.Null, token);
        return false;
    }

    private static bool IsQuotaDiagnostic(string provider, string diagnostic)
    {
        if (diagnostic.StartsWith("ERROR: ", StringComparison.OrdinalIgnoreCase))
            diagnostic = diagnostic[7..];

        if ((provider, diagnostic) is
            ("agy", "Quota exceeded" or "Quota exceeded.") or
            ("codex", "You've hit your usage limit." or
                "You exceeded your current quota, please check your plan and billing details.") or
            ("claude", "Claude AI usage limit reached") or
            ("copilot", "You have exceeded your premium request allowance."))
            return true;

        if (!diagnostic.StartsWith('{'))
            return false;

        try
        {
            using var document = JsonDocument.Parse(diagnostic, new() { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != 1
                || !(properties[0].Name == "error" || provider == "codex" && properties[0].Name == "detail")
                || !HasUniqueProperties(properties[0].Value))
                return false;

            var error = properties[0].Value;
            if (error.TryGetProperty("status", out var status)
                && !(status.ValueKind == JsonValueKind.String && status.ValueEquals("RESOURCE_EXHAUSTED")
                    || status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var number) && number == 429))
                return false;

            if (provider == "agy" && error.TryGetProperty("details", out _))
                return !error.TryGetProperty("type", out _) && HasGoogleQuotaReason(error);

            var identifiers = error.EnumerateObject().Where(property => property.Name is "code" or "type").ToArray();
            return identifiers.Length > 0 && identifiers.All(property =>
                property.Value.ValueKind == JsonValueKind.String
                && (provider, property.Value.GetString()) is
                    ("agy", "QUOTA_EXCEEDED" or "QUOTA_EXHAUSTED") or
                    ("codex", "insufficient_quota" or "usage_limit_reached") or
                    ("copilot", "premium_request_quota_exceeded"));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasGoogleQuotaReason(JsonElement error)
    {
        if (!error.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number
            || !code.TryGetInt32(out var number) || number != 429
            || !error.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String
            || !status.ValueEquals("RESOURCE_EXHAUSTED")
            || !error.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Array)
            return false;

        var reasons = details.EnumerateArray().Where(detail =>
            HasUniqueProperties(detail) && detail.TryGetProperty("@type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.ValueEquals("type.googleapis.com/google.rpc.ErrorInfo")).ToArray();
        return reasons.Length == 1 && reasons[0].TryGetProperty("reason", out var reason)
            && reason.ValueKind == JsonValueKind.String
            && reason.GetString() is "QUOTA_EXCEEDED" or "QUOTA_EXHAUSTED";
    }

    private static bool HasUniqueProperties(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }
}
