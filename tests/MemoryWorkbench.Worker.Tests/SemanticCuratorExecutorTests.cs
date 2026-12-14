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
    public async Task Copilot_runs_without_tools_and_parses_assessments_from_jsonl()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new CopilotFixture("""
            printf '%s\n' '{"type":"assistant.message","data":{"content":"```json\n{\"assessments\":[{\"pendingMemoryId\":\"p1\",\"relation\":\"Contradicts\",\"targetMemoryId\":\"a1\",\"rationale\":\"Different fact\"},{\"pendingMemoryId\":\"out-of-scope\",\"relation\":\"Distinct\",\"targetMemoryId\":null,\"rationale\":\"Ignore\"}]}\n```"}}'
            """);

        var advice = Assert.Single(await fixture.AdviseAsync());
        Assert.Equal(new SemanticCuratorAssessment(
            "p1", SemanticCuratorRelation.Contradicts, "a1", "Different fact", "semantic-curator:copilot:stub-model"),
            advice);
        Assert.Equal(new[]
        {
            "--available-tools=ask_user", "--no-ask-user", "--no-bash-env", "--disable-builtin-mcps", "--no-custom-instructions",
            "--no-auto-update", "--sync-session=off", "--log-level=none", "--silent", "--stream=off", "--output-format=json",
            "--model=stub-model"
        }, File.ReadAllLines(fixture.Arguments));
        var prompt = File.ReadAllText(fixture.Prompt);
        Assert.Contains("id=p1", prompt);
        Assert.Contains("id=a1", prompt);
        Assert.Contains(@"\u0040/path/attachment", prompt);
        Assert.DoesNotContain('@', prompt);
        Assert.False(Directory.Exists(File.ReadAllText(fixture.CliHome)));
    }

    [Fact]
    public async Task Cli_advises_on_first_observation_and_uses_existing_scope_tags()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new CopilotFixture("""
            printf '%s\n' '{"type":"assistant.message","data":{"content":"{\"assessments\":[],\"tagProposals\":[{\"memoryId\":\"p1\",\"tags\":[\" Scope-Tag \",\"invalid slug\"],\"rationale\":\"Matches vocabulary\"}]}"}}'
            """);

        var advice = await fixture.AdviseOnFirstObservationAsync();
        Assert.Empty(advice.Assessments);
        var proposal = Assert.Single(advice.TagProposals);
        Assert.Equal("p1", proposal.MemoryId);
        Assert.Equal(new[] { "scope-tag" }, proposal.Tags);
        Assert.Contains("""["scope-tag (3)"]""", File.ReadAllText(fixture.Prompt));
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
        }.Where(entry => entry.Value is not null)).Build();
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

        public Task<SemanticCuratorAdvice> AdviseOnFirstObservationAsync()
        {
            var (pending, _) = Records();
            return advisor.AdviseAsync(pending.Project, MaintenanceRole.Curator, [pending], [], [new("scope-tag", 3)]);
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

    [WorkerPostgreSqlFact]
    public async Task Executor_persists_first_observation_tags_and_backfills_with_concurrent_addition()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_tags_{Guid.NewGuid():N}";
        const string scope = "/synthetic/tag-worker";
        var now = DateTimeOffset.UtcNow;
        var planner = new MemoryMaintenancePlanner();

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var metrics = new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>());
            var reader = new AuthorizedSyntheticVerificationEvidenceReader();
            var baseExecutor = new MemoryMaintenanceExecutor(repository, planner, reader, metrics);

            AgentMemorySubmission Submission(string id) => new()
            {
                SubmissionId = id,
                Project = scope,
                Text = $"Different observation {id}.",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = id, Locator = "turn/1" }
            };

            var initial = Submission("initial");
            var first = (await repository.SubmitAsync(initial, now, CancellationToken.None)).Memory;
            var firstAdvisor = new StubTagAdvisor((role, candidates, context, vocabulary, _) =>
            {
                Assert.Equal(MaintenanceRole.Curator, role);
                Assert.Equal(first.Id, Assert.Single(candidates).Id);
                Assert.Empty(context);
                Assert.Empty(vocabulary);
                return Task.FromResult(new SemanticCuratorAdvice([], [new(first.Id, ["scope-tag"], "First observation tag.", "first-advisor")]));
            });
            var firstExecutor = new MemoryMaintenanceExecutor(repository, planner, reader, metrics, firstAdvisor);
            await firstExecutor.RunAsync("tags-first", scope, MaintenanceRole.Curator, 10, null, CancellationToken.None);
            var replay = await repository.SubmitAsync(initial, now, CancellationToken.None);
            Assert.False(replay.Created);
            Assert.Equal(new[] { "scope-tag" }, replay.Memory.Tags);
            await Assert.ThrowsAsync<MemorySubmissionConflictException>(() =>
                repository.SubmitAsync(initial with { Tags = ["scope-tag"] }, now, CancellationToken.None));

            var old = (await repository.SubmitAsync(Submission("old"), now.AddMinutes(1), CancellationToken.None)).Memory;
            var newer = (await repository.SubmitAsync(Submission("newer"), now.AddMinutes(2), CancellationToken.None)).Memory;
            await baseExecutor.RunAsync("tags-activate", scope, MaintenanceRole.Curator, 10, null, CancellationToken.None);
            var pending = (await repository.SubmitAsync(Submission("pending"), now.AddMinutes(3), CancellationToken.None)).Memory;
            var backfillAdvisor = new StubTagAdvisor(async (role, candidates, context, vocabulary, _) =>
            {
                Assert.Equal(MaintenanceRole.TagBackfill, role);
                Assert.Equal(old.Id, Assert.Single(candidates).Id);
                Assert.Empty(context);
                Assert.Equal(new[] { new SemanticCuratorTagFrequency("scope-tag", 1) }, vocabulary);
                await repository.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand("tags-rival", scope, role, 1, now),
                    planner, [], CancellationToken.None,
                    tagProposals: [new(old.Id, ["winner"], "Concurrent addition.", "rival-advisor")]);
                return new(
                    [new(old.Id, SemanticCuratorRelation.Contradicts, newer.Id, "Ignore relation.", "backfill-advisor")],
                    [new(old.Id, ["loser"], "Stale advice.", "backfill-advisor"),
                     new(newer.Id, ["unprompted"], "Outside budget.", "backfill-advisor"),
                     new(pending.Id, ["unprompted"], "Outside role.", "backfill-advisor")]);
            });
            var executor = new MemoryMaintenanceExecutor(repository, planner, reader, metrics, backfillAdvisor);
            var run = await executor.RunAsync("tags-backfill", scope, MaintenanceRole.TagBackfill, 1, null, CancellationToken.None);
            Assert.Equal(0, run.ChangedItems);
            Assert.Equal(3, run.Backfill!.ReceivedProposals);
            Assert.Equal(1, run.Backfill.UsableProposals);
            Assert.Contains("not applied", run.Backfill.Reason);
            var updated = (await repository.GetAsync(old.Id, CancellationToken.None))!;
            Assert.Equal(new[] { "winner" }, updated.Tags);
            Assert.Equal(MemoryLifecycle.Active, updated.Lifecycle);
            Assert.Empty((await repository.GetAsync(newer.Id, CancellationToken.None))!.Tags);
            Assert.Empty((await repository.GetAsync(pending.Id, CancellationToken.None))!.Tags);
            var history = await repository.GetHistoryAsync(old.Id, CancellationToken.None);
            var addition = Assert.Single(history, entry => entry.AddedTags is not null);
            Assert.Equal("rival-advisor", addition.Actor);
            Assert.Equal("TagBackfill", addition.Transition);
            Assert.Equal(new[] { "winner" }, addition.AddedTags);
            Assert.Contains("Concurrent addition.", addition.Reason);

            var tagged = Submission("agent-tags") with { Tags = ["agent-tag"] };
            await repository.SubmitAsync(tagged, now.AddMinutes(4), CancellationToken.None);
            Assert.False((await repository.SubmitAsync(tagged, now, CancellationToken.None)).Created);
            await Assert.ThrowsAsync<MemorySubmissionConflictException>(() =>
                repository.SubmitAsync(tagged with { Tags = [] }, now, CancellationToken.None));

            var skipped = await baseExecutor.RunAsync(
                "tags-skipped", scope, MaintenanceRole.TagBackfill, 1, null, CancellationToken.None);
            Assert.Equal(0, skipped.Backfill!.AttemptedBatches);
            Assert.Equal("No curator attempt.", skipped.Backfill.Reason);

            var brokenBackfill = new MemoryMaintenanceExecutor(repository, planner, reader, metrics,
                new StubTagAdvisor((_, _, _, _, _) => throw new InvalidOperationException("Provider unavailable")));
            var failedAdviceRun = await brokenBackfill.RunAsync(
                "tags-fail-open", scope, MaintenanceRole.TagBackfill, 1, null, CancellationToken.None);
            Assert.Equal(0, failedAdviceRun.ChangedItems);
            Assert.Equal(1, failedAdviceRun.Backfill!.ProviderFailures);
            Assert.Empty((await repository.GetAsync(newer.Id, CancellationToken.None))!.Tags);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [WorkerPostgreSqlFact]
    public async Task Backfill_carries_only_selected_valid_proposals_using_full_per_record_counts()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_vocabulary_{Guid.NewGuid():N}";
        const string scope = "/synthetic/tag-worker";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();

            AgentMemoryRecord Observation(string id, DateTimeOffset submittedAt, params string[] tags) =>
                AgentMemoryFactory.Create(new AgentMemorySubmission
                {
                    SubmissionId = id,
                    Project = scope,
                    Text = $"Different observation {id}.",
                    SubmittedBy = "agent",
                    Kind = AgentMemoryKind.Observation,
                    Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = id, Locator = "turn/1" }
                }, submittedAt) with { Lifecycle = MemoryLifecycle.Active, Tags = tags };

            var frequencySeeds = Enumerable.Range(0, SemanticCuratorProtocol.MaximumScopeTags)
                .SelectMany(index => new[]
                {
                    Observation($"tag-{index}-a", now, $"tag-{index:D3}", $"tag-{index:D3}"),
                    Observation($"tag-{index}-b", now, $"tag-{index:D3}")
                }).ToArray();
            var hiddenTag = Observation("hidden-tag", now, "zz-hidden");
            var foreign = Observation("foreign", now, "zz-hidden") with { Project = "/synthetic/other" };
            var expired = Observation("expired", now, "zz-hidden") with { ValidUntilUtc = now.AddSeconds(-1) };
            var candidates = Enumerable.Range(0, SemanticCuratorProtocol.MaximumPendingPerPrompt + 2)
                .Select(index => Observation($"candidate-{index}", now.AddSeconds(index))).ToArray();
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(frequencySeeds);
                seed.Insert(hiddenTag, foreign, expired);
                seed.Insert(candidates);
                await seed.SaveChangesAsync();
            }

            var calls = new List<(string[] Ids, IReadOnlyList<SemanticCuratorTagFrequency> Vocabulary)>();
            var advisor = new StubTagAdvisor((_, batch, _, vocabulary, _) =>
            {
                calls.Add((batch.Select(record => record.Id).ToArray(), vocabulary));
                var proposals = calls.Count == 1
                    ? new SemanticCuratorTagProposal[]
                    {
                        new(candidates[0].Id, [" ZZ-Hidden ", "zz-hidden", "bad tag"], "Valid.", "test"),
                        new(candidates[0].Id, ["ignored-duplicate"], "Duplicate.", "test"),
                        new(candidates[1].Id, ["zz-hidden"], "Valid.", "test"),
                        new(candidates[2].Id, ["zz-hidden"], " ", "test"),
                        new(candidates[2].Id, ["ignored-later"], "Duplicate.", "test"),
                        new(candidates[3].Id, ["zz-hidden"], "Missing identity.", " "),
                        new(candidates[4].Id, ["bad tag"], "Invalid slug.", "test"),
                        new(candidates[12].Id, ["zz-hidden"], "Outside this batch.", "test"),
                        new(candidates[13].Id, ["zz-hidden"], "Outside run budget.", "test"),
                        new(hiddenTag.Id, ["zz-hidden"], "Already tagged.", "test")
                    }
                    : throw new InvalidOperationException("Second batch unavailable.");
                return Task.FromResult(new SemanticCuratorAdvice([], proposals));
            });

            var repository = new AgentMemoryRepository(store);
            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var executor = new MemoryMaintenanceExecutor(repository, new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()), advisor);
            var run = await executor.RunAsync("tags-frequency", scope, MaintenanceRole.TagBackfill,
                candidates.Length - 1, null, CancellationToken.None);

            Assert.Equal(2, calls.Count);
            Assert.Equal(candidates.Take(12).Select(record => record.Id), calls[0].Ids);
            Assert.Equal(candidates[12].Id, Assert.Single(calls[1].Ids));
            Assert.Equal(SemanticCuratorProtocol.MaximumScopeTags, calls[0].Vocabulary.Count);
            Assert.All(calls[0].Vocabulary, entry => Assert.Equal(2, entry.RecordCount));
            Assert.Equal(new SemanticCuratorTagFrequency("tag-127", 2), calls[0].Vocabulary[^1]);
            Assert.Equal(new SemanticCuratorTagFrequency("zz-hidden", 3), calls[1].Vocabulary[0]);
            Assert.Equal(calls[0].Vocabulary.Take(127), calls[1].Vocabulary.Skip(1));
            Assert.Equal(2, run.ChangedItems);
            Assert.Equal(candidates.Length, run.EligibleItems);
            Assert.Equal(candidates.Length - 1, run.ExaminedItems);
            Assert.Equal(2, run.Backfill!.AttemptedBatches);
            Assert.Equal(1, run.Backfill.ProviderFailures);
            Assert.Equal(10, run.Backfill.ReceivedProposals);
            Assert.Equal(2, run.Backfill.UsableProposals);
            Assert.True(run.BudgetExhausted);
            foreach (var candidate in candidates.Take(2))
                Assert.Equal(new[] { "zz-hidden" }, (await repository.GetAsync(candidate.Id, CancellationToken.None))!.Tags);
            foreach (var candidate in candidates.Skip(2))
                Assert.Empty((await repository.GetAsync(candidate.Id, CancellationToken.None))!.Tags);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [WorkerPostgreSqlFact]
    public Task Backfill_persists_first_chunk_when_shared_deadline_expires_in_second_chunk() =>
        RunInterruptedBackfillAsync(cancelExternally: false);

    [WorkerPostgreSqlFact]
    public Task Backfill_propagates_external_cancellation_without_persisting() =>
        RunInterruptedBackfillAsync(cancelExternally: true);

    private static async Task RunInterruptedBackfillAsync(bool cancelExternally)
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_worker_deadline_{Guid.NewGuid():N}";
        const string scope = "/synthetic/backfill-deadline";
        const string runId = "tags-interrupted";
        const int chunkSize = SemanticCuratorProtocol.MaximumPendingPerPrompt;
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var candidates = Enumerable.Range(0, 2 * chunkSize + 1)
                .Select(index => AgentMemoryFactory.Create(new AgentMemorySubmission
                {
                    SubmissionId = $"candidate-{index}",
                    Project = scope,
                    Text = $"Different observation {index}.",
                    SubmittedBy = "agent",
                    Kind = AgentMemoryKind.Observation,
                    Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = $"candidate-{index}", Locator = "turn/1" }
                }, now.AddMinutes(-1).AddSeconds(index)) with { Lifecycle = MemoryLifecycle.Active })
                .ToArray();
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(candidates);
                await seed.SaveChangesAsync();
            }

            var clock = new ManualTimeProvider();
            using var callerCancellation = new CancellationTokenSource();
            var calls = new List<string[]>();
            var secondChunkToken = CancellationToken.None;
            var advisor = new StubTagAdvisor((_, batch, _, _, token) =>
            {
                calls.Add(batch.Select(record => record.Id).ToArray());
                if (calls.Count == 1)
                    clock.Advance(TimeSpan.FromSeconds(40));
                else if (calls.Count == 2)
                {
                    secondChunkToken = token;
                    if (cancelExternally)
                        callerCancellation.Cancel();
                    else
                        clock.Advance(TimeSpan.FromSeconds(20));
                }

                token.ThrowIfCancellationRequested();
                return Task.FromResult(new SemanticCuratorAdvice([], batch.Select(record =>
                    new SemanticCuratorTagProposal(record.Id, ["deadline-test"], "Valid.", "test")).ToArray()));
            });

            var repository = new AgentMemoryRepository(store);
            using var metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
            var executor = new MemoryMaintenanceExecutor(repository, new MemoryMaintenancePlanner(),
                new AuthorizedSyntheticVerificationEvidenceReader(),
                new WorkbenchMetrics(metricsServices.GetRequiredService<IMeterFactory>()), advisor, clock);
            Task<MemoryMaintenanceRun> RunAsync() => executor.RunAsync(runId, scope, MaintenanceRole.TagBackfill,
                candidates.Length, null, callerCancellation.Token);

            if (cancelExternally)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(RunAsync);
                Assert.Null(await repository.GetMaintenanceRunAsync(runId, CancellationToken.None));
            }
            else
            {
                var run = await RunAsync();
                Assert.Equal(chunkSize, run.ChangedItems);
                var persistedRun = await repository.GetMaintenanceRunAsync(runId, CancellationToken.None);
                Assert.NotNull(persistedRun);
                Assert.Equal(chunkSize, persistedRun.ChangedItems);
                Assert.True(persistedRun.Backfill!.DeadlineReached);
                Assert.Equal(2, persistedRun.Backfill.AttemptedBatches);
                Assert.False(persistedRun.BudgetExhausted);
            }

            Assert.Equal(2, calls.Count);
            Assert.True(secondChunkToken.IsCancellationRequested);
            Assert.Equal(candidates.Take(chunkSize).Select(record => record.Id), calls[0]);
            Assert.Equal(candidates.Skip(chunkSize).Take(chunkSize).Select(record => record.Id), calls[1]);
            var taggedCount = cancelExternally ? 0 : chunkSize;
            foreach (var candidate in candidates.Take(taggedCount))
                Assert.Equal(new[] { "deadline-test" }, (await repository.GetAsync(candidate.Id, CancellationToken.None))!.Tags);
            foreach (var candidate in candidates.Skip(taggedCount))
            {
                Assert.Empty((await repository.GetAsync(candidate.Id, CancellationToken.None))!.Tags);
                Assert.Empty(await repository.GetHistoryAsync(candidate.Id, CancellationToken.None));
            }
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<OneShotTimer> timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan)
                throw new NotSupportedException("The test clock supports one-shot timers only.");

            var timer = new OneShotTimer(callback, state, dueTime);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            foreach (var timer in timers)
                timer.Advance(elapsed);
        }

        private sealed class OneShotTimer(TimerCallback callback, object? state, TimeSpan remaining) : ITimer
        {
            private bool disposed;

            public void Advance(TimeSpan elapsed)
            {
                if (disposed || remaining == Timeout.InfiniteTimeSpan)
                    return;

                remaining -= elapsed;
                if (remaining > TimeSpan.Zero)
                    return;

                remaining = Timeout.InfiniteTimeSpan;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubTagAdvisor(
        Func<MaintenanceRole, IReadOnlyList<AgentMemoryRecord>, IReadOnlyList<AgentMemoryRecord>,
            IReadOnlyList<SemanticCuratorTagFrequency>, CancellationToken, Task<SemanticCuratorAdvice>> handler) : ISemanticCuratorAdvisor
    {
        public Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync(
            string scopeKey,
            IReadOnlyList<AgentMemoryRecord> pendingRecords,
            IReadOnlyList<AgentMemoryRecord> activeRecords,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Expected role-aware semantic advice.");

        public Task<SemanticCuratorAdvice> AdviseAsync(
            string scopeKey,
            MaintenanceRole role,
            IReadOnlyList<AgentMemoryRecord> candidates,
            IReadOnlyList<AgentMemoryRecord> activeRecords,
            IReadOnlyList<SemanticCuratorTagFrequency> scopeTags,
            CancellationToken cancellationToken = default) =>
            handler(role, candidates, activeRecords, scopeTags, cancellationToken);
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
