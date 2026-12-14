using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("localhost", "*", true)]
    [InlineData("memory.localhost", "*", true)]
    [InlineData("127.0.0.1", "*", true)]
    [InlineData("[::1]", "*", true)]
    [InlineData("memory.dev", "*", false)]
    [InlineData("memory.dev", "localhost;*.localhost;*.dev;127.0.0.1;[::1]", true)]
    [InlineData("memory.dev", "memory.dev", true)]
    [InlineData("dev", "localhost;*.dev", false)]
    [InlineData(".dev", "localhost;*.dev", false)]
    [InlineData("evil.example", "localhost;*.localhost;*.dev;127.0.0.1;[::1]", false)]
    public void Local_operator_host_allows_loopback_and_explicit_allowed_hosts_only(
        string host, string allowedHosts, bool expected)
    {
        Assert.Equal(expected, MemoryScopeManagementEndpoints.IsAllowedOperatorHost(host, allowedHosts));
    }

    [PostgreSqlFact]
    public async Task Tag_backfill_persists_bounded_request_and_runs_it_after_restart_in_exact_scope()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        var database = $"mwb_tag_backfill_{Guid.NewGuid():N}";
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            var isolatedConnection = new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString;
            const string scope = "TagBackfill/Service";
            const string otherScope = "tagbackfill/Service";
            var first = Observation(scope, "first", DateTimeOffset.UnixEpoch);
            var second = Observation(scope, "second", DateTimeOffset.UnixEpoch.AddSeconds(1));
            var foreign = Observation(otherScope, "foreign", DateTimeOffset.UnixEpoch);
            var tagged = Observation(scope, "tagged", DateTimeOffset.UnixEpoch.AddSeconds(-1)) with { Tags = ["manual"] };
            string runId;
            await using (var accepting = new BackfillApp(isolatedConnection))
            {
                using var client = accepting.CreateClient();
                await accepting.Services.GetRequiredService<DurableJobWorker>().StopAsync(CancellationToken.None);
                var token = await GetOperatorTokenAsync(client);
                const string route = "/api/memory/tag-backfill";
                using var missingToken = await client.PostAsJsonAsync(route, new { scope, maxItems = 1 });
                Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
                var store = accepting.Services.GetRequiredService<IDocumentStore>();
                await using (var seed = store.LightweightSession())
                {
                    seed.Insert(first, second, foreign, tagged);
                    await seed.SaveChangesAsync();
                }

                foreach (var invalid in new[]
                {
                    new { scope, maxItems = 0 },
                    new { scope, maxItems = 1001 },
                    new { scope = "", maxItems = 1 },
                    new { scope = scope + " ", maxItems = 1 }
                })
                {
                    using var rejected = await PostScopeChangeAsync(client, route, invalid, token);
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                }

                using var accepted = await PostScopeChangeAsync(client, route, new { scope, maxItems = 1 }, token);
                Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
                runId = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(runId));

                await using var query = store.QuerySession();
                var job = Assert.Single(await query.Query<DurableJob>().ToListAsync());
                Assert.Equal(DurableJobKind.TagBackfill, job.Kind);
                Assert.Equal(runId, job.Id);
                Assert.Equal(scope, job.TargetId);
                Assert.Equal(1, job.MaxItems);
                Assert.Null(await query.LoadAsync<MemoryMaintenanceRun>(runId));
                Assert.Equal(first.Tags, (await query.LoadAsync<AgentMemoryRecord>(first.Id))!.Tags);
            }

            await using var restarted = new BackfillApp(isolatedConnection, advisor: new BackfillAdvisor([first.Id, second.Id, foreign.Id, tagged.Id]));
            using var fresh = restarted.CreateClient();
            var run = await WaitForRunAsync(fresh, scope, runId);
            Assert.Equal(scope, run.Project);
            Assert.Equal(MaintenanceRole.TagBackfill, run.Role);
            Assert.Equal(1, run.MaxItems);
            Assert.Equal(2, run.EligibleItems);
            Assert.Equal(1, run.ExaminedItems);
            Assert.Equal(1, run.ChangedItems);
            Assert.True(run.BudgetExhausted);
            Assert.Empty(await ReadAsync<MemoryMaintenanceRun[]>(fresh, RunsPath(otherScope)));

            var changed = await ReadAsync<AgentMemoryRecord>(fresh, $"/api/memory/{first.Id}");
            Assert.Equal(new[] { "database" }, changed.Tags);
            Assert.Equal(first with { Tags = changed.Tags }, changed);
            Assert.Equal(tagged.Tags, (await ReadAsync<AgentMemoryRecord>(fresh, $"/api/memory/{tagged.Id}")).Tags);
            Assert.Equal(second.Tags, (await ReadAsync<AgentMemoryRecord>(fresh, $"/api/memory/{second.Id}")).Tags);
            Assert.Equal(foreign.Tags, (await ReadAsync<AgentMemoryRecord>(fresh, $"/api/memory/{foreign.Id}")).Tags);

            var audit = Assert.Single(await ReadAsync<MemoryHistoryEntry[]>(fresh, $"/api/memory/{first.Id}/history"));
            Assert.Equal(runId, audit.RunId);
            Assert.Equal(nameof(MaintenanceRole.TagBackfill), audit.Transition);
            Assert.Equal("test-advisor", audit.Actor);
            Assert.Equal(changed.Tags, audit.AddedTags);
            Assert.Equal(first.Lifecycle, audit.Lifecycle);
            Assert.Equal(first.Verification, audit.Verification);
            Assert.Empty(await ReadAsync<MemoryHistoryEntry[]>(fresh, $"/api/memory/{tagged.Id}/history"));
            Assert.Empty(await ReadAsync<MemoryHistoryEntry[]>(fresh, $"/api/memory/{second.Id}/history"));
            Assert.Empty(await ReadAsync<MemoryHistoryEntry[]>(fresh, $"/api/memory/{foreign.Id}/history"));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Backfill_preserves_primary_failure_when_quota_fallback_cannot_start()
    {
        Action? exhaust = null;
        var primary = new BackfillAdvisor([]);
        var route = new ProviderRoute<ISemanticCuratorAdvisor>(quota =>
        {
            exhaust = quota;
            return primary;
        }, _ => NoOpSemanticCuratorAdvisor.Instance);
        var result = await MemoryMaintenanceExecutor.RunCuratorBatchAsync(route, cli =>
        {
            if (cli == primary)
                exhaust!();
            return Task.FromResult(SemanticCuratorAdvice.Empty with
            {
                Response = cli == primary ? CuratorResponse.ProviderFailure : CuratorResponse.NotAttempted
            });
        }, default);
        Assert.Same(NoOpSemanticCuratorAdvisor.Instance, route.Current);
        Assert.Equal(CuratorResponse.ProviderFailure, result.Response);
    }

    [PostgreSqlFact]
    public async Task Copilot_jsonl_backfill_persists_tags_and_distinguishes_zero_change_outcomes()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        var database = $"mwb_jsonl_{Guid.NewGuid():N}";
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            await create.ExecuteNonQueryAsync();

        DirectoryInfo? launcher = null;
        try
        {
            var isolated = new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString;
            var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "CuratorFixture.exe" : "CuratorFixture");
            Assert.True(File.Exists(executable), executable);
            if (!OperatingSystem.IsWindows())
            {
                // A user-local SDK is invisible to the isolated apphost. Pin only the fixture to the test runtime.
                launcher = Directory.CreateTempSubdirectory("mwb-fixture-");
                var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                var root = Path.GetFullPath(Path.Combine(runtime, "../../.."));
                var host = Path.Combine(root, "dotnet");
                static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
                var script = $"#!/bin/sh\nexec {Quote(host)} {Quote(executable + ".dll")} \"$@\"\n";
                executable = Path.Combine(launcher.FullName, "fixture");
                File.WriteAllText(executable, script);
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            var advisor = new CliSemanticCuratorAdvisor(new SemanticCuratorOptions
            {
                Enabled = true, Provider = "copilot", AllowedProviders = "copilot", Executable = executable, TimeoutSeconds = 5
            });
            await using var app = new BackfillApp(isolated, advisor);
            using var client = app.CreateClient();
            var token = await GetOperatorTokenAsync(client);
            var store = app.Services.GetRequiredService<IDocumentStore>();
            foreach (var scenario in new[] { "valid", "missing", "invalid", "truncated", "partial", "wrong-shape", "empty", "failure", "timeout", "rejected" })
            {
                var scope = $"Fixture/{scenario}";
                var records = Enumerable.Range(0, 3)
                    .Select(i => Observation(scope, $"{scenario}-{i}", DateTimeOffset.UnixEpoch.AddSeconds(i))
                        with { Text = $"Ångström 界 {i}" }).ToArray();
                await using (var seed = store.LightweightSession())
                {
                    seed.Insert(records);
                    await seed.SaveChangesAsync();
                }

                using var accepted = await PostScopeChangeAsync(client, "/api/memory/tag-backfill", new { scope, maxItems = 3 }, token);
                Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
                var runId = (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;
                var run = await WaitForRunAsync(client, scope, runId);
                var stats = Assert.IsType<BackfillDiagnostics>(run.Backfill);
                Assert.DoesNotContain("synthetic-secret", JsonSerializer.Serialize(run));
                Assert.Equal(3, run.EligibleItems);
                Assert.Equal(3, run.ExaminedItems);
                Assert.False(run.BudgetExhausted);
                Assert.Equal(1, stats.AttemptedBatches);
                Assert.Equal(scenario is "failure" or "timeout" ? 1 : 0, stats.ProviderFailures);
                Assert.Equal(scenario is "missing" or "invalid" or "truncated" or "partial" or "wrong-shape" ? 1 : 0, stats.InvalidOutputs);
                Assert.Equal(scenario == "empty" ? 1 : 0, stats.EmptyResponses);
                Assert.Equal(scenario is "valid" or "rejected" ? 3 : 0, stats.ReceivedProposals);
                Assert.Equal(scenario == "valid" ? 3 : 0, stats.UsableProposals);
                Assert.Equal(stats.UsableProposals, run.ChangedItems);
                Assert.Equal(scenario switch
                {
                    "valid" => null,
                    "failure" or "timeout" => "Curator provider failed.",
                    "empty" => "Curator returned empty advice.",
                    "rejected" => "Proposals were rejected.",
                    _ => "Missing or invalid curator output."
                }, stats.Reason);
                for (var i = 0; i < records.Length; i++)
                {
                    var stored = await ReadAsync<AgentMemoryRecord>(client, $"/api/memory/{records[i].Id}");
                    Assert.Equal(scenario == "valid" ? new[] { $"fixture-{i}" } : [], stored.Tags);
                    if (scenario == "valid")
                    {
                        var history = await ReadAsync<MemoryHistoryEntry[]>(client, $"/api/memory/{stored.Id}/history");
                        Assert.Contains("Ångström 界", Assert.Single(history).Reason);
                    }
                }
            }
        }
        finally
        {
            launcher?.Delete(recursive: true);
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static AgentMemoryRecord Observation(string scope, string id, DateTimeOffset submittedAt) =>
        AgentMemoryFactory.Create(new AgentMemorySubmission
        {
            SubmissionId = id,
            Project = scope,
            SubmittedBy = "synthetic-agent",
            Kind = AgentMemoryKind.Observation,
            Text = "PostgreSQL database backups run in Docker on the homelab server.",
            Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "fixture", Locator = $"record/{id}" }
        }, submittedAt) with { Lifecycle = MemoryLifecycle.Active };

    private static string RunsPath(string scope) => $"/api/memory-maintenance/runs?scope={Uri.EscapeDataString(scope)}";

    private static async Task<MemoryMaintenanceRun> WaitForRunAsync(HttpClient client, string scope, string runId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (true)
            {
                var runs = await ReadAsync<MemoryMaintenanceRun[]>(client, RunsPath(scope), timeout.Token);
                if (runs.SingleOrDefault(run => run.Id == runId) is { } completed)
                    return completed;

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Tag backfill run '{runId}' did not complete in scope '{scope}'.");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpClient client, string path, CancellationToken cancellationToken = default)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken))!;
    }

    private sealed class BackfillApp(string connectionString, ISemanticCuratorAdvisor? advisor = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:workbench", connectionString);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new AddressFilter(IPAddress.Loopback));
                if (advisor is not null)
                    services.AddSingleton<ISemanticCuratorAdvisor>(advisor);
            });
        }
    }

    private sealed class BackfillAdvisor(string[] memoryIds) : ISemanticCuratorAdvisor
    {
        public Task<IReadOnlyList<SemanticCuratorAssessment>> AdviseAsync(
            string scopeKey, IReadOnlyList<AgentMemoryRecord> pendingRecords, IReadOnlyList<AgentMemoryRecord> activeRecords,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SemanticCuratorAssessment>>([]);

        public Task<SemanticCuratorAdvice> AdviseAsync(
            string scopeKey, MaintenanceRole role, IReadOnlyList<AgentMemoryRecord> candidates,
            IReadOnlyList<AgentMemoryRecord> activeRecords, IReadOnlyList<SemanticCuratorTagFrequency> scopeTags,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SemanticCuratorAdvice([], memoryIds.Select(id =>
                new SemanticCuratorTagProposal(id, ["Database", "database"], "Synthetic tag proposal.", "test-advisor"))
                .ToArray()));
    }
}
