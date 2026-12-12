using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class CliRepositoryVerificationAdvisorTests
{
    [Fact]
    public async Task CodexCuratorUsesPrivateNonRepositoryDirectoryAndStdin()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var candidate = Input().Candidate;
        using var stub = new StubCli($$"""
            set -eu
            test "$PWD" = "$HOME"
            test "$PWD" = "$CODEX_HOME"
            test "$PWD" = "$TMPDIR"
            test ! -e .git
            printf '%s' "$PWD" > "${0%/*}/cwd"
            printf '%s\n' "$@" > "${0%/*}/args"
            cat > "${0%/*}/stdin"
            printf '%s' '{"assessments":[],"tagProposals":[{"memoryId":"{{candidate.Id}}","tags":["example"],"rationale":"Example tag"}]}'
            """);
        var advisor = new CliSemanticCuratorAdvisor(new SemanticCuratorOptions
        {
            Enabled = true, Provider = "codex", Executable = stub.Executable
        });
        var result = await advisor.AdviseAsync(candidate.Project, MaintenanceRole.Curator, [candidate], [], []);
        Assert.Equal(candidate.Id, Assert.Single(result.TagProposals).MemoryId);
        Assert.Contains("--skip-git-repo-check", stub.Read("args"));
        Assert.DoesNotContain(candidate.Id, stub.Read("args"));
        Assert.Contains(candidate.Id, stub.Read("stdin"));
        Assert.False(Directory.Exists(stub.Read("cwd")));
    }

    [Theory]
    [InlineData("agy", "--sandbox", "--mode", "plan", "--output-format")]
    [InlineData("codex", "--sandbox", "read-only", "--ephemeral", "--ignore-user-config")]
    [InlineData("copilot", "--available-tools=ask_user", "--no-ask-user", "--no-bash-env", "--disable-builtin-mcps")]
    public async Task RunsAllowlistedProviderWithIsolatedStateAndReadOnlyOptions(
        string provider, string first, string second, string third, string fourth)
    {
        if (OperatingSystem.IsWindows())
            return;

        var input = Input();
        var output = Encoding.UTF8.GetString(Encode(Decision(input)));
        if (provider == "agy")
            output = JsonSerializer.Serialize(new { status = "SUCCESS", response = output });

        using var stub = new StubCli($$"""
            set -eu
            [ "$PWD" = "$HOME" ]
            [ "$PWD" = "$XDG_CONFIG_HOME" ]
            [ "$PWD" = "$TMPDIR" ]
            [ "$PATH" = "/usr/bin:/bin" ]
            [ "$PWD" != "${0%/*}" ]
            printf '%s\n' "$PWD" > "${0%/*}/cwd"
            printf '%s\n' "$@" > "${0%/*}/args"
            cat > "${0%/*}/stdin"
            cat <<'RESULT'
            {{output}}
            RESULT
            """);

        var advisor = stub.Advisor(provider);
        var result = await advisor.AdviseAsync([input], CancellationToken.None, CancellationToken.None);

        Assert.Equal(new RepositoryVerificationVerdict(VerificationOutcome.Supports, 10, 11, "The lines support the claim."),
            Assert.Single(result).Value);
        Assert.Equal($"repository-verifier:{provider}:test-model", advisor.Identity);
        var args = stub.Read("args").Split('\n');
        Assert.Contains(first, args);
        Assert.Contains(second, args);
        Assert.Contains(third, args);
        Assert.Contains(fourth, args);
        Assert.Contains("--model=test-model", args);
        Assert.False(Directory.Exists(stub.Read("cwd").Trim()));
        var stdin = stub.Read("stdin");
        if (provider == "agy")
        {
            Assert.Contains("--print=Assess each claim", stub.Read("args"));
            Assert.Empty(stdin);
        }
        else
        {
            Assert.Contains("Assess each claim", stdin);
            Assert.Contains("\\u0040local", stdin);
        }
    }

    [Theory]
    [InlineData("Supported", VerificationOutcome.Supports)]
    [InlineData("supports", VerificationOutcome.Supports)]
    [InlineData("Contradicted", VerificationOutcome.Refutes)]
    [InlineData("refutes", VerificationOutcome.Refutes)]
    public void AcceptsExactAbsoluteLineCitation(string outcome, VerificationOutcome expected)
    {
        var input = Input();
        var decision = Decision(input) with { Outcome = outcome };
        var result = CliRepositoryVerificationAdvisor.Parse(Encode(decision), [input]);

        Assert.Equal(expected, Assert.Single(result).Value.Outcome);
    }

    [Theory]
    [InlineData("other.txt", 10, 11, "one\n two ", "Supported", "Evidence")]
    [InlineData("file.txt", 9, 10, "one\n two ", "Supported", "Evidence")]
    [InlineData("file.txt", 10, 12, "one\n two ", "Supported", "Evidence")]
    [InlineData("file.txt", 11, 10, "one\n two ", "Supported", "Evidence")]
    [InlineData("file.txt", 10, 11, "one\ntwo", "Supported", "Evidence")]
    [InlineData("file.txt", 10, 11, "one\n two ", "stale", "Evidence")]
    [InlineData("file.txt", 10, 11, "one\n two ", "Inconclusive", "Evidence")]
    [InlineData("file.txt", 10, 11, "one\n two ", "Supported", " ")]
    [InlineData("file.txt", 10, 11, "one\n two ", "Supported", "One\ntwo")]
    public void RejectsUnverifiedCitation(string path, int firstLine, int lastLine, string quote, string outcome,
        string rationale)
    {
        var input = Input();
        var output = Encode(new StubDecision(input.Candidate.Id, outcome, path, firstLine, lastLine, quote, rationale));

        Assert.Empty(CliRepositoryVerificationAdvisor.Parse(output, [input]));
    }

    [Fact]
    public void RejectsDuplicateAndUnrequestedDecisionsAndOversizedRationale()
    {
        var input = Input();
        var decision = Decision(input);
        Assert.Empty(CliRepositoryVerificationAdvisor.Parse(Encode(decision, decision), [input]));
        Assert.Empty(CliRepositoryVerificationAdvisor.Parse(Encode(decision with { Id = "unrequested" }), [input]));
        Assert.Empty(CliRepositoryVerificationAdvisor.Parse(Encode(decision with { Rationale = new string('a', 513) }), [input]));
    }

    [Theory]
    [InlineData("agy", "{\"status\":\"FAILURE\",\"response\":\"[]\"}")]
    [InlineData("codex", "```json\n[]\n```")]
    [InlineData("copilot", "[{\"id\":")]
    public async Task IgnoresMalformedProviderOutput(string provider, string output)
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = new StubCli($$"""
            cat <<'RESULT'
            {{output}}
            RESULT
            """);
        var result = await stub.Advisor(provider).AdviseAsync([Input()], CancellationToken.None, CancellationToken.None);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopsAtProviderTimeoutOrSharedDeadline(bool sharedDeadline)
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = new StubCli("sleep 30");
        using var deadline = new CancellationTokenSource();
        if (sharedDeadline)
            deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        var elapsed = Stopwatch.StartNew();

        var result = await stub.Advisor("codex", timeout: sharedDeadline ? 30 : 1)
            .AdviseAsync([Input()], deadline.Token, CancellationToken.None);

        Assert.Empty(result);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Stub ran for {elapsed.Elapsed}.");
    }

    [Fact]
    public async Task RejectsDisallowedProviderAndRelativeExecutableBeforeStarting()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = new StubCli("touch \"${0%/*}/started\"");
        Assert.Empty(await stub.Advisor("codex", allowlist: "agy,copilot")
            .AdviseAsync([Input()], CancellationToken.None, CancellationToken.None));
        Assert.Empty(await stub.Advisor("codex", executable: Path.GetFileName(stub.Executable))
            .AdviseAsync([Input()], CancellationToken.None, CancellationToken.None));
        Assert.False(stub.Exists("started"));
    }

    [Fact]
    public async Task IgnoresOversizedInputAndOutput()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var stub = new StubCli("""
            touch "${0%/*}/started"
            head -c 33000 /dev/zero
            """);
        var advisor = stub.Advisor("codex");
        var input = Input();
        Assert.Empty(await advisor.AdviseAsync([input with { Lines = [new string('a', 33000)] }],
            CancellationToken.None, CancellationToken.None));
        Assert.False(stub.Exists("started"));

        Assert.Empty(await advisor.AdviseAsync([input], CancellationToken.None, CancellationToken.None));
        Assert.True(stub.Exists("started"));
    }

    private static byte[] Encode(params StubDecision[] decisions) =>
        JsonSerializer.SerializeToUtf8Bytes(decisions, JsonSerializerOptions.Web);

    private static StubDecision Decision(RepositoryVerificationInput input) =>
        new(input.Candidate.Id, "Supported", input.Path, 10, 11, "one\n two ", "The lines support the claim.");

    private static RepositoryVerificationInput Input()
    {
        var candidate = AgentMemoryFactory.Create(new AgentMemorySubmission
        {
            SubmissionId = "candidate",
            Project = "example",
            Text = "Example repository claim with @local.",
            SubmittedBy = "unit-test",
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence { SourceType = "git", SourceId = "example", Locator = "file.txt#L10-L11" }
        }, DateTimeOffset.UtcNow);
        return new(candidate, new string('a', 40), "file.txt", new string('b', 64), 10, ["one", " two "]);
    }

    private sealed record StubDecision(string Id, string Outcome, string Path, int FirstLine, int LastLine, string Quote,
        string Rationale);

    private sealed class StubCli : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mwb-advisor-test-");
        public string Executable => Path.Combine(directory.FullName, "stub-cli");

        public StubCli(string script)
        {
            File.WriteAllText(Executable, "#!/bin/sh\n" + script + "\n", new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public CliRepositoryVerificationAdvisor Advisor(string provider, int timeout = 10,
            string allowlist = "agy,codex,copilot", string? executable = null) =>
            new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Verifier:Provider"] = provider,
                ["Verifier:AllowedProviders"] = allowlist,
                ["Verifier:Executable"] = executable ?? Executable,
                ["Verifier:Model"] = "test-model",
                ["Verifier:TimeoutSeconds"] = timeout.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).Build().GetSection("Verifier"));

        public string Read(string name) => File.ReadAllText(Path.Combine(directory.FullName, name));
        public bool Exists(string name) => File.Exists(Path.Combine(directory.FullName, name));
        public void Dispose() => directory.Delete(recursive: true);
    }
}
