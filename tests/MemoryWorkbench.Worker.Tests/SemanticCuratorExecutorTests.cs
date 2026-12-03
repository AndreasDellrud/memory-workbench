using System.Diagnostics.Metrics;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed class CliSemanticCuratorAdvisorTests
{
    [Fact]
    public void FromConfiguration_defaults_to_noop_when_disabled()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        var advisor = CliSemanticCuratorAdvisor.FromConfiguration(config);
        Assert.Same(NoOpSemanticCuratorAdvisor.Instance, advisor);
    }

    [Fact]
    public void FromConfiguration_creates_cli_advisor_when_enabled()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SemanticCurator:Enabled"] = "true",
                ["SemanticCurator:Provider"] = "agy",
                ["SemanticCurator:Executable"] = "/nonexistent/agy"
            })
            .Build();
        var advisor = CliSemanticCuratorAdvisor.FromConfiguration(config);
        Assert.IsType<CliSemanticCuratorAdvisor>(advisor);
    }

    [Theory]
    [InlineData(true, "copilot", "agy,codex", "copilot", "outside", "agy,codex")]
    [InlineData(true, "agy", "copilot", "agy", "outside", "copilot")]
    [InlineData(true, "copilot", null, "copilot", "outside", "agy,codex")]
    [InlineData(true, "agy", "", "agy", "outside", "")]
    [InlineData(true, "", "agy,codex", null, "Unknown", "agy,codex")]
    [InlineData(true, "unknown-sensitive-value", "agy,unknown-sensitive-value", null, "Unknown", "agy")]
    [InlineData(false, "copilot", "copilot", "copilot", "Disabled", "copilot")]
    [InlineData(true, " Copilot ", " COPILOT , copilot, ", "copilot", null, "copilot")]
    [InlineData(true, "codex", null, "codex", null, "agy,codex")]
    public void Configuration_selects_only_known_allowlisted_providers_and_reports_safe_status(
        bool enabled, string provider, string? allowlist, string? expectedProvider, string? reason,
        string expectedAllowlist)
    {
        var advisor = CliSemanticCuratorAdvisor.FromConfiguration(
            Config(enabled, provider, allowlist), out var status);

        Assert.Equal(enabled, status.Enabled);
        Assert.Equal(expectedProvider, status.Provider);
        Assert.Equal(expectedAllowlist, string.Join(',', status.AllowedProviders));
        Assert.Equal(reason is null, status.Active);
        if (reason is null)
        {
            Assert.IsType<CliSemanticCuratorAdvisor>(advisor);
            Assert.Null(status.Reason);
        }
        else
        {
            Assert.Same(NoOpSemanticCuratorAdvisor.Instance, advisor);
            Assert.Contains(reason, status.Reason);
        }
    }

    [Fact]
    public async Task Advisor_fails_open_to_empty_when_executable_is_missing()
    {
        var advisor = new CliSemanticCuratorAdvisor(new SemanticCuratorOptions
        {
            Enabled = true,
            Provider = "agy",
            Executable = "/nonexistent/memory-workbench-missing-binary"
        });
        var (pending, active) = Records();
        var result = await advisor.AdviseAsync(active.Project, [pending], [active]);
        Assert.Empty(result);
    }

    [Fact]
    public async Task Copilot_runs_without_tools_and_parses_assessments_from_silent_stdout()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new CopilotFixture("""
            printf '%s\n' '```json'
            printf '%s\n' '{"assessments":[{"pendingMemoryId":"p1","relation":"Contradicts","targetMemoryId":"a1","rationale":"Different fact"},{"pendingMemoryId":"out-of-scope","relation":"Distinct","targetMemoryId":null,"rationale":"Ignore"}]}'
            printf '%s\n' '```'
            """);

        var advice = Assert.Single(await fixture.AdviseAsync());
        Assert.Equal(new SemanticCuratorAssessment(
            "p1", SemanticCuratorRelation.Contradicts, "a1", "Different fact", "semantic-curator:copilot:stub-model"),
            advice);
        Assert.Equal(new[]
        {
            "--available-tools=ask_user", "--no-ask-user", "--disable-builtin-mcps", "--no-custom-instructions",
            "--no-auto-update", "--sync-session=off", "--log-level=none", "--silent", "--stream=off",
            "--model=stub-model"
        }, File.ReadAllLines(fixture.Arguments));
        var prompt = File.ReadAllText(fixture.Prompt);
        Assert.Contains("id=p1", prompt);
        Assert.Contains("id=a1", prompt);
        Assert.Contains(@"\u0040/path/attachment", prompt);
        Assert.DoesNotContain('@', prompt);
        Assert.False(Directory.Exists(File.ReadAllText(fixture.CliHome)));
    }

    [Theory]
    [InlineData("printf 'malformed'")]
    [InlineData("printf '%s' '{\"assessments\":[{\"pendingMemoryId\":\"p1\",\"relation\":\"Distinct\",\"rationale\":\"valid\"}]}'; exit 2")]
    [InlineData("printf '%s' '{\"assessments\":[{\"pendingMemoryId\":\"p1\",\"relation\":\"Distinct\",\"rationale\":\"valid\"}]}'; head -c 262144 /dev/zero")]
    [InlineData("exec sleep 60")]
    public async Task Copilot_returns_empty_advice_when_invocation_fails(string responseCommand)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new CopilotFixture(responseCommand);
        Assert.Empty(await fixture.AdviseAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.True(File.Exists(fixture.Prompt));
        Assert.False(Directory.Exists(File.ReadAllText(fixture.CliHome)));
    }

    private static IConfiguration Config(bool enabled, string provider, string? allowlist, string? executable = null)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SemanticCurator:Enabled"] = enabled.ToString(),
            ["SemanticCurator:Provider"] = provider,
            ["SemanticCurator:AllowedProviders"] = allowlist,
            ["SemanticCurator:Executable"] = executable,
            ["SemanticCurator:Model"] = "stub-model",
            ["SemanticCurator:TimeoutSeconds"] = "5"
        }).Build();
    }

    private static (AgentMemoryRecord Pending, AgentMemoryRecord Active) Records()
    {
        var now = DateTimeOffset.UnixEpoch;
        var active = new AgentMemoryRecord
        {
            Id = "a1",
            SubmissionId = "sub-a1",
            Project = "/synthetic/p",
            Kind = AgentMemoryKind.Observation,
            Text = "Fact A",
            SubmittedBy = "agent",
            Authority = MemoryAuthority.AgentObservation,
            Lifecycle = MemoryLifecycle.Active,
            Verification = MemoryVerification.Unverified,
            Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "s1", Locator = "1" },
            SubmittedAtUtc = now.AddMinutes(-5)
        };
        var pending = active with
        {
            Id = "p1",
            SubmissionId = "sub-p1",
            Text = "Fact B @/path/attachment",
            Lifecycle = MemoryLifecycle.Pending,
            SubmittedAtUtc = now
        };

        return (pending, active);
    }

    private sealed class CopilotFixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mwb-copilot-test-");
        private readonly ISemanticCuratorAdvisor advisor;

        public CopilotFixture(string responseCommand)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException();

            var executable = Path.Combine(directory.FullName, "copilot stub");
            File.WriteAllText(executable, $$"""
                #!/bin/sh
                set -eu
                test "$COPILOT_HOME" = "$PWD"
                test "$COPILOT_CACHE_HOME" = "$PWD"
                printf '%s\n' "$@" > "{{Arguments}}"
                printf '%s' "$COPILOT_HOME" > "{{CliHome}}"
                cat > "{{Prompt}}"
                {{responseCommand}}
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            advisor = CliSemanticCuratorAdvisor.FromConfiguration(Config(true, "copilot", "copilot", executable));
        }

        public string Arguments => Path.Combine(directory.FullName, "args");
        public string CliHome => Path.Combine(directory.FullName, "cli-home");
        public string Prompt => Path.Combine(directory.FullName, "prompt");

        public Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync()
        {
            var (pending, active) = Records();
            return advisor.AdviseAsync(active.Project, [pending], [active]);
        }

        public void Dispose() => directory.Delete(recursive: true);
    }

    [Fact]
    public void ExtractAgyResponse_reads_response_from_final_success_json_line()
    {
        var stdout = """
            some diagnostic preamble
            {"status":"SUCCESS","conversation_id":"abc","response":"{\"assessments\":[]}"}
            """;

        var extracted = CliSemanticCuratorAdvisor.ExtractAgyResponse(stdout);
        Assert.Equal("{\"assessments\":[]}", extracted);
    }

    [Fact]
    public void ExtractAgyResponse_returns_null_on_error_status_or_invalid_json()
    {
        Assert.Null(CliSemanticCuratorAdvisor.ExtractAgyResponse("""{"status":"ERROR","response":"bad"}"""));
        Assert.Null(CliSemanticCuratorAdvisor.ExtractAgyResponse("not json"));
    }
}

public sealed partial class MemoryMaintenanceExecutorTests
{
    [WorkerPostgreSqlFact]
    public async Task Executor_applies_semantic_advisor_assessments_and_persists_disputed_and_duplicate_states()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_sem_{Guid.NewGuid():N}";
        var scope = "/synthetic/semantic-worker";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var existing = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "sem-1",
                Project = scope,
                Text = "Live Memory Workbench API listens on 127.0.0.1:5117.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-1", Locator = "turn/1" }
            }, now.AddMinutes(-5), CancellationToken.None)).Memory;

            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var baseExecutor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()));
            await baseExecutor.RunAsync("curator-sem-init", scope, MaintenanceRole.Curator, 10, existing.Id, CancellationToken.None);

            var contradicting = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "sem-2",
                Project = scope,
                Text = "Live Memory Workbench API listens on port 9090.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-2", Locator = "turn/2" }
            }, now, CancellationToken.None)).Memory;

            var fakeAdvisor = new StubSemanticCuratorAdvisor((_, pending, _) =>
            [
                new SemanticCuratorAssessment(
                    pending.Single().Id,
                    SemanticCuratorRelation.Contradicts,
                    existing.Id,
                    "Different API port claimed.",
                    "semantic-curator:stub")
            ]);

            var semanticExecutor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()),
                fakeAdvisor);

            var run = await semanticExecutor.RunAsync(
                "curator-sem-run",
                scope,
                MaintenanceRole.Curator,
                10,
                contradicting.Id,
                CancellationToken.None);

            Assert.Equal(2, run.ChangedItems);
            var updatedExisting = await repository.GetAsync(existing.Id, CancellationToken.None);
            var updatedNew = await repository.GetAsync(contradicting.Id, CancellationToken.None);
            Assert.Equal(MemoryLifecycle.Disputed, updatedExisting!.Lifecycle);
            Assert.Equal(MemoryLifecycle.Disputed, updatedNew!.Lifecycle);
            Assert.Equal(existing.Id, updatedNew.RelatedMemoryId);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [WorkerPostgreSqlFact]
    public async Task Executor_degrades_to_deterministic_curation_when_semantic_advisor_throws()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_sem_fail_{Guid.NewGuid():N}";
        var scope = "/synthetic/semantic-fallback";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var first = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "fallback-1",
                Project = scope,
                Text = "Existing observation.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-1", Locator = "turn/1" }
            }, now.AddMinutes(-2), CancellationToken.None)).Memory;

            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var baseExecutor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()));
            await baseExecutor.RunAsync("curator-fallback-1", scope, MaintenanceRole.Curator, 10, first.Id, CancellationToken.None);

            var second = (await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "fallback-2",
                Project = scope,
                Text = "Second observation while advisor is broken.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "src-2", Locator = "turn/2" }
            }, now, CancellationToken.None)).Memory;

            var brokenAdvisor = new StubSemanticCuratorAdvisor((_, _, _) =>
                throw new InvalidOperationException("Simulated provider outage"));

            var executor = new MemoryMaintenanceExecutor(
                repository,
                new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()),
                brokenAdvisor);

            var run = await executor.RunAsync(
                "curator-fallback-2",
                scope,
                MaintenanceRole.Curator,
                10,
                second.Id,
                CancellationToken.None);

            Assert.Equal(1, run.ChangedItems);
            var persisted = await repository.GetAsync(second.Id, CancellationToken.None);
            Assert.Equal(MemoryLifecycle.Active, persisted!.Lifecycle);
            Assert.Equal(MemoryVerification.Unverified, persisted.Verification);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private sealed class StubSemanticCuratorAdvisor(
        Func<string, IReadOnlyList<AgentMemoryRecord>, IReadOnlyList<AgentMemoryRecord>, IReadOnlyList<SemanticCuratorAssessment>> handler)
        : ISemanticCuratorAdvisor
    {
        public Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync(
            string scopeKey,
            IReadOnlyList<AgentMemoryRecord> pendingRecords,
            IReadOnlyList<AgentMemoryRecord> activeRecords,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(scopeKey, pendingRecords, activeRecords));
    }
}
