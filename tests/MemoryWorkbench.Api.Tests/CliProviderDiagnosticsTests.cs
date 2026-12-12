using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class CliProviderDiagnosticsTests
{
    private const string CodexQuota = """{"error":{"code":"insufficient_quota"}}""";

    [Theory]
    [InlineData("codex", CodexQuota, false, 1, true)]
    [InlineData("codex", "ERROR: You've hit your usage limit.", false, 1, true)]
    [InlineData("codex", """{"detail":{"type":"usage_limit_reached","resets_at":1700000000}}""", false, 1, true)]
    [InlineData("agy", "Error: Quota exceeded", false, 1, true)]
    [InlineData("agy", """{"error":{"status":"RESOURCE_EXHAUSTED","code":429,"details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"QUOTA_EXHAUSTED"}]}}""", false, 1, true)]
    [InlineData("agy", """{"error":{"type":"RATE_LIMIT_EXCEEDED","status":"RESOURCE_EXHAUSTED","code":429,"details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"QUOTA_EXHAUSTED"}]}}""", false, 1, false)]
    [InlineData("copilot", "Error: You have exceeded your premium request allowance.", false, 1, true)]
    [InlineData("codex", CodexQuota, true, 1, false)]
    [InlineData("codex", CodexQuota, false, 0, false)]
    [InlineData("codex", "HTTP 429: Too many requests", false, 1, false)]
    [InlineData("codex", """{"error":{"code":"rate_limit_exceeded"}}""", false, 1, false)]
    [InlineData("codex", """{"error":{"code":"invalid_api_key","message":"insufficient_quota"}}""", false, 1, false)]
    [InlineData("codex", """{"error":{"code":"insufficient_quota","status":401}}""", false, 1, false)]
    [InlineData("codex", """{"error":{"code":"invalid_api_key","code":"insufficient_quota"}}""", false, 1, false)]
    [InlineData("codex", "Prompt rejected: " + CodexQuota, false, 1, false)]
    [InlineData("codex", CodexQuota + "\nError: authentication failed", false, 1, false)]
    [InlineData("agy", """{"error":{"code":429,"status":"RESOURCE_EXHAUSTED"}}""", false, 1, false)]
    [InlineData("agy", """{"error":{"status":"RESOURCE_EXHAUSTED","code":429,"details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"RATE_LIMIT_EXCEEDED"}]}}""", false, 1, false)]
    [InlineData("copilot", CodexQuota, false, 1, false)]
    public async Task OnlyAnExplicitQuotaDiagnosticOnFailedStderrSignalsQuota(
        string provider, string diagnostic, bool stdout, int exitCode, bool expectedQuota)
    {
        if (OperatingSystem.IsWindows())
            return;

        using var cli = new StubCli(FormattableString.Invariant($$"""
            cat >/dev/null
            cat <<'DIAGNOSTIC' >&{{(stdout ? 1 : 2)}}
            {{diagnostic}}
            DIAGNOSTIC
            exit {{exitCode}}
            """));
        await AssertSignalsAsync(cli.Executable, provider, expectedAttempts: 1, expectedQuota ? 1 : 0);
    }

    [Fact]
    public async Task OversizedStderrCannotSignalQuota()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var cli = new StubCli("""
            cat >/dev/null
            printf '%s\n' 'Error: Quota exceeded' >&2
            head -c 100000 /dev/zero | tr '\000' ' ' >&2
            exit 1
            """);
        await AssertSignalsAsync(cli.Executable, "agy", expectedAttempts: 1, expectedQuota: 0);
    }

    [Fact]
    public async Task ExecutableThatCannotStartDoesNotSignalAnAttempt()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var cli = new StubCli("exit 1", executable: false);
        await AssertSignalsAsync(cli.Executable, "codex", expectedAttempts: 0, expectedQuota: 0);
    }

    [Fact]
    public async Task CancellationAfterStartingNeverSignalsQuota()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var cli = new StubCli("""
            printf '%s\n' 'Error: Quota exceeded' >&2
            exit 1
            """);
        var record = Candidate();
        using var curatorCancellation = new CancellationTokenSource();
        var curator = Curator(cli.Executable, "agy", curatorCancellation.Cancel, UnexpectedQuota);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            curator.AdviseAsync(record.Project, [record], [], curatorCancellation.Token));
        Assert.True(curatorCancellation.IsCancellationRequested);

        using var verifierCancellation = new CancellationTokenSource();
        var verifier = Verifier(cli.Executable, "agy", verifierCancellation.Cancel, UnexpectedQuota);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            verifier.AdviseAsync([Input(record)], CancellationToken.None, verifierCancellation.Token));
        Assert.True(verifierCancellation.IsCancellationRequested);

        static void UnexpectedQuota() => Assert.Fail("Cancelled advisor signaled quota.");
    }

    private static async Task AssertSignalsAsync(string executable, string provider, int expectedAttempts, int expectedQuota)
    {
        var record = Candidate();
        var attempts = 0;
        var quotas = 0;
        var curator = Curator(executable, provider, () => attempts++, () => quotas++);
        Assert.Empty(await curator.AdviseAsync(record.Project, [record], []));
        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(expectedQuota, quotas);

        attempts = 0;
        quotas = 0;
        var verifier = Verifier(executable, provider, () => attempts++, () => quotas++);
        Assert.Empty(await verifier.AdviseAsync([Input(record)], CancellationToken.None, CancellationToken.None));
        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(expectedQuota, quotas);
    }

    private static CliSemanticCuratorAdvisor Curator(string executable, string provider, Action onAttempt, Action onQuota) =>
        new(new SemanticCuratorOptions
        {
            Enabled = true,
            Provider = provider,
            AllowedProviders = provider,
            Executable = executable,
            TimeoutSeconds = 5
        })
        {
            OnAttempt = onAttempt,
            OnQuota = onQuota
        };

    private static CliRepositoryVerificationAdvisor Verifier(string executable, string provider, Action onAttempt, Action onQuota) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Verifier:Provider"] = provider,
            ["Verifier:AllowedProviders"] = provider,
            ["Verifier:Executable"] = executable,
            ["Verifier:TimeoutSeconds"] = "5"
        }).Build().GetSection("Verifier"))
        {
            OnAttempt = onAttempt,
            OnQuota = onQuota
        };

    private static AgentMemoryRecord Candidate() => AgentMemoryFactory.Create(new AgentMemorySubmission
    {
        SubmissionId = "candidate",
        Project = "example",
        Text = "Example repository claim.",
        SubmittedBy = "unit-test",
        Kind = AgentMemoryKind.Observation,
        Evidence = new MemoryEvidence { SourceType = "git", SourceId = "example", Locator = "file.txt#L1" }
    }, DateTimeOffset.UtcNow);

    private static RepositoryVerificationInput Input(AgentMemoryRecord record) =>
        new(record, new string('a', 40), "file.txt", new string('b', 64), 1, ["Example repository line."]);

    private sealed class StubCli : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mwb-cli-diagnostics-");
        internal string Executable => Path.Combine(directory.FullName, "cli");

        internal StubCli(string script, bool executable = true)
        {
            File.WriteAllText(Executable, "#!/bin/sh\n" + script + "\n");
            if (executable && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => directory.Delete(recursive: true);
    }
}
