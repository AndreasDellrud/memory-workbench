using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("limit=1.5")]
    [InlineData("offset=-1")]
    [InlineData("offset=100001")]
    [InlineData("offset=2147483648")]
    [InlineData("scopeKind=unknown")]
    [InlineData("lifecycle=1")]
    [InlineData("lifecycle=Active,Stale")]
    [InlineData("kind=unknown")]
    [InlineData("verification=unknown")]
    [InlineData("sort=unknown")]
    [InlineData("project=a&scope=a")]
    [InlineData("scope=a&scope=b")]
    [InlineData("scope=owner:")]
    [InlineData("project=")]
    [InlineData("unknown=1")]
    public async Task Inspection_rejects_invalid_queries_before_reading_the_store(string query)
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/api/memory/search?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("days=6")]
    [InlineData("days=91")]
    [InlineData("days=7.5")]
    [InlineData("days=")]
    [InlineData("days=7&days=14")]
    [InlineData("window=30")]
    public async Task Statistics_reject_invalid_windows_before_reading_the_store(string query)
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/api/memory/stats?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    [PostgreSqlFact]
    public async Task Statistics_roll_up_utc_days_and_increment_legacy_rows()
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        using var services = app.Services.CreateScope();
        var store = services.ServiceProvider.GetRequiredService<IDocumentStore>();
        var writer = services.ServiceProvider.GetRequiredService<RetrievalStatisticsWriter>();
        var dataSource = services.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        var scope = "stats-legacy-" + Guid.NewGuid().ToString("N");
        var scopeId = "scope:" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope)));
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-6);
        var atUtc = new DateTimeOffset(date.ToDateTime(new TimeOnly(23, 30)), TimeSpan.Zero);

        await store.Storage.Database.EnsureStorageExistsAsync(typeof(RetrievalStatistics));
        await using (var seed = dataSource.CreateCommand("""
            insert into memory_workbench.mt_doc_retrievalstatistics (id, data)
            values (@id, jsonb_build_object('Id', @id, 'Scope', @scope, 'RetrievalCount', 4,
                'HitCount', 3, 'AbstentionCount', 1, 'LastRetrievedAtUtc', @at))
            """))
        {
            seed.Parameters.AddWithValue("id", scopeId);
            seed.Parameters.AddWithValue("scope", scope);
            seed.Parameters.AddWithValue("at", atUtc.AddDays(-1));
            await seed.ExecuteNonQueryAsync();
        }

        await using (var query = store.QuerySession())
        {
            var legacy = (await query.LoadAsync<RetrievalStatistics>(scopeId))!;
            Assert.Equal(0, legacy.RestCount);
            Assert.Equal(0, legacy.McpCount);
            Assert.Null(legacy.LatencyHistogram);
        }

        var memoryId = "stats-" + Guid.NewGuid().ToString("N");
        await Task.WhenAll(
            writer.RecordAsync(scope, false, [memoryId, memoryId], RetrievalChannel.Rest,
                atUtc.ToOffset(TimeSpan.FromHours(2)), default,
                new RetrievalMeasurement(TimeSpan.FromMilliseconds(17), true, true, RetrievalAbstention.None)),
            writer.RecordAsync(scope, true, [], RetrievalChannel.Mcp, atUtc.AddMinutes(-1), default,
                new RetrievalMeasurement(TimeSpan.FromMilliseconds(5), false, false, RetrievalAbstention.EmptyScope)));

        await using (var query = store.QuerySession())
        {
            var memory = (await query.LoadAsync<RetrievalStatistics>("memory:" + memoryId))!;
            Assert.Equal(1, memory.RetrievalCount);
            Assert.Equal(atUtc, memory.LastRetrievedAtUtc);
            Assert.Null(memory.LatencyHistogram);
        }

        using var response = await client.GetAsync("/api/memory/stats?days=7");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore);
        var statistics = (await response.Content.ReadFromJsonAsync<MemoryStatistics>(Json))!;
        Assert.Equal(Enumerable.Range(0, 7).Select(date.AddDays), statistics.Daily.Select(day => day.Date));
        var quality = new RetrievalQuality(2, 1, 1, 1, 0.5, 1, 0, 0, 5, 20);
        Assert.Equal(new DailyRetrievalStatistics(date, 2, 1, 1, 1, 1) { RetrievalQuality = quality }, statistics.Daily[0]);
        Assert.Equal(new DailyRetrievalStatistics(date.AddDays(1), 0, 0, 0, 0, 0), statistics.Daily[1]);
        var activity = Assert.Single(statistics.Scopes, row => row.Scope == scope);
        Assert.Equal(new ScopeActivity(scope, MemoryScopeKind.Project, 0, 0, 6, 4, 2, 1, 1, atUtc)
        {
            RetrievalQuality = quality
        }, activity);

        var defaultWindow = (await client.GetFromJsonAsync<MemoryStatistics>("/api/memory/stats", Json))!;
        Assert.Equal(30, defaultWindow.Daily.Count);
        Assert.Equal(statistics.Daily.Sum(day => day.RetrievalQuality.SampleCount), statistics.RecentRetrievalQuality.SampleCount);
        var maximumWindow = (await client.GetFromJsonAsync<MemoryStatistics>("/api/memory/stats?days=90", Json))!;
        Assert.Equal(90, maximumWindow.Daily.Count);
    }

    [Fact]
    public async Task Inspection_rejects_oversized_search()
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/api/memory/search?q=" + new string('a', 257));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/memory/stats")]
    [InlineData("/api/memory/scopes")]
    [InlineData("/api/memory/search")]
    public async Task Inspection_routes_are_blocked_for_restricted_companions(string route)
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        using var response = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [PostgreSqlFact]
    public async Task Local_inspection_summarizes_and_searches_across_scopes_while_context_stays_exact()
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        var key = Guid.NewGuid().ToString("N");
        var project = "/synthetic/Inspection-" + key;
        var owner = "owner:Inspection-" + key;
        var other = project + "-other";
        var now = DateTimeOffset.UtcNow;
        var active = Record(project, "active", MemoryLifecycle.Active, 1) with
        {
            Text = $"Matched TeXt {key} with 100%_literal and <img src=x onerror=alert(1)>",
            SubmittedBy = "Ada" + key,
            Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "Source" + key, Locator = "Turn/" + key },
            Uncertainty = "Tentative" + key
        };
        var stale = Record(project, "stale", MemoryLifecycle.Stale, 2);
        var disputed = Record(project, "disputed", MemoryLifecycle.Disputed, 3) with { Verification = MemoryVerification.Contested };
        var superseded = Record(project, "superseded", MemoryLifecycle.Superseded, 4);
        var duplicate = Record(project, "duplicate", MemoryLifecycle.Duplicate, 5);
        var pending = Record(project, "pending", MemoryLifecycle.Pending, 6);
        var conversation = Record(project, "conversation", MemoryLifecycle.Excluded, 7) with { Kind = AgentMemoryKind.Conversation };
        conversation = conversation with { SubmittedAtUtc = conversation.SubmittedAtUtc.ToOffset(TimeSpan.FromHours(-8)) };
        var cold = Record(project, "cold", MemoryLifecycle.Active, 10) with { Text = new string('x', 200) };
        var ownerActive = Record(owner, "owner", MemoryLifecycle.Active, 8);
        var otherActive = Record(other, "other", MemoryLifecycle.Active, 9);
        var tied = Record(other, "tie", MemoryLifecycle.Duplicate, 9);

        using var services = app.Services.CreateScope();
        var store = services.ServiceProvider.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(active, stale, disputed, superseded, duplicate, pending, conversation, ownerActive, otherActive, tied);
            session.Store(new MemoryHistoryEntry
            {
                Id = active.Id + ":submitted",
                MemoryId = active.Id,
                AtUtc = active.SubmittedAtUtc,
                Actor = active.SubmittedBy,
                Lifecycle = active.Lifecycle,
                Verification = active.Verification,
                Transition = "Submitted",
                Reason = "Synthetic inspection fixture."
            });
            await session.SaveChangesAsync();
        }

        using var summaryResponse = await client.GetAsync("/api/memory/scopes");
        summaryResponse.EnsureSuccessStatusCode();
        Assert.True(summaryResponse.Headers.CacheControl!.NoStore);
        var scopes = (await summaryResponse.Content.ReadFromJsonAsync<MemoryScopeSummary[]>(Json))!;
        var summary = Assert.Single(scopes, row => row.Project == project);
        Assert.Equal(new MemoryScopeSummary(project, MemoryScopeKind.Project, 7, 1, 6, 1, 1, 1, 1, 1, 1,
            conversation.SubmittedAtUtc), summary);
        Assert.Equal(MemoryScopeKind.Owner, Assert.Single(scopes, row => row.Project == owner).ScopeKind);

        var encoded = Uri.EscapeDataString(project);
        var legacy = (await client.GetFromJsonAsync<AgentMemoryRecord[]>("/api/memory?project=" + encoded, Json))!;
        Assert.Equal(new[] { active.Id, stale.Id, disputed.Id, superseded.Id, duplicate.Id, pending.Id, conversation.Id },
            legacy.Select(record => record.Id));

        var exact = await Search($"scope={encoded}&limit=2&offset=1");
        Assert.Equal(7, exact.TotalCount);
        Assert.Equal(2, exact.Limit);
        Assert.Equal(1, exact.Offset);
        Assert.Equal(new[] { pending.Id, duplicate.Id }, exact.Items.Select(record => record.Id));
        Assert.Empty((await Search($"project={encoded.ToLowerInvariant()}")).Items);
        Assert.Empty((await Search($"project={encoded}&offset=100000&limit=100")).Items);
        Assert.Equal(active.Id, Assert.Single((await Search($"project={encoded}&sort=oldest&limit=1")).Items).Id);

        foreach (var query in new[] { "matched text", "ada" + key, "source" + key, "turn/" + key, "tentative" + key, "%_" })
            Assert.Equal(active.Id, Assert.Single((await Search($"project={encoded}&q={Uri.EscapeDataString(query)}")).Items).Id);

        Assert.Equal(ownerActive.Id, Assert.Single((await Search($"q={key}&scopeKind=Owner&lifecycle=Active")).Items).Id);
        Assert.Equal(disputed.Id, Assert.Single((await Search($"q={key}&scopeKind=Project&lifecycle=Disputed&verification=Contested")).Items).Id);
        Assert.Equal(conversation.Id, Assert.Single((await Search($"project={encoded}&kind=Conversation")).Items).Id);
        var all = await Search($"q={key}");
        Assert.Equal(10, all.TotalCount);
        Assert.Equal(25, all.Limit);
        Assert.Equal(new[] { otherActive.Id, tied.Id }.OrderDescending(StringComparer.Ordinal),
            all.Items.Take(2).Select(record => record.Id));
        Assert.Equal(ownerActive.Id, all.Items[2].Id);

        var context = (await client.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?project=" + encoded, Json))!;
        Assert.Equal(active.Id, Assert.Single(context.Memories).Id);
        var empty = (await client.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?project=" + key, Json))!;
        Assert.True(empty.Abstained);
        using var broadContext = await client.GetAsync("/api/context?q=" + key);
        Assert.Equal(HttpStatusCode.BadRequest, broadContext.StatusCode);

        await using var mcp = await ConnectMcp(client);
        var mcpExact = await ReadContext(mcp, owner);
        Assert.False(mcpExact.IsError ?? false);
        var mcpMemory = Assert.Single(mcpExact.StructuredContent!.Value.GetProperty("memories").EnumerateArray());
        Assert.Equal(ownerActive.Id, mcpMemory.GetProperty("id").GetString());
        var mcpPartial = await ReadContext(mcp, key);
        Assert.True(mcpPartial.StructuredContent!.Value.GetProperty("abstained").GetBoolean());

        var reads = await WaitForReadsAsync(key, 2);
        AssertReadCounts(reads, 2, 0, 2);
        Assert.Equal(0, reads.TotalCount);
        Assert.Null(reads.LatestSubmittedAtUtc);
        AssertReadCounts(await WaitForReadsAsync(project, 1), 1, 1, 0);
        AssertReadCounts(await WaitForReadsAsync(owner, 1), 1, 1, 0);

        // A later concurrent batch must increment the same scope and memory without losing reads.
        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?scope=" + encoded, Json)));
        Assert.All(responses, response => Assert.False(response!.Abstained));
        var projectReads = await WaitForReadsAsync(project, 9);
        AssertReadCounts(projectReads, 9, 9, 0);

        var statsPage = await client.GetFromJsonAsync<JsonElement>("/api/memory/search?q=" + key);
        var items = statsPage.GetProperty("items").EnumerateArray().ToArray();
        foreach (var item in items)
        {
            var id = item.GetProperty("id").GetString();
            Assert.Equal(id == active.Id ? 9 : id == ownerActive.Id ? 1 : 0,
                item.GetProperty("retrievalCount").GetInt64());
            var lastRead = item.GetProperty("lastRetrievedAtUtc");
            if (id == active.Id)
                Assert.Equal(projectReads.LastRetrievedAtUtc, lastRead.GetDateTimeOffset());
            else if (id == ownerActive.Id)
                Assert.True(lastRead.GetDateTimeOffset() >= now);
            else
                Assert.Equal(JsonValueKind.Null, lastRead.ValueKind);
        }

        var detail = await client.GetFromJsonAsync<JsonElement>("/api/memory/" + active.Id);
        Assert.Equal(9, detail.GetProperty("retrievalCount").GetInt64());
        Assert.Equal(projectReads.LastRetrievedAtUtc, detail.GetProperty("lastRetrievedAtUtc").GetDateTimeOffset());

        var limitedContext = (await client.GetFromJsonAsync<ProjectKnowledgeContext>(
            "/api/context?scope=" + encoded + "&limit=1", Json))!;
        Assert.True(limitedContext.Truncated);
        Assert.True(limitedContext.Abstained);
        await WaitForReadsAsync(project, 10);

        await using (var session = store.LightweightSession())
        {
            session.Store(cold);
            await session.SaveChangesAsync();
        }

        var dashboard = (await client.GetFromJsonAsync<MemoryStatistics>("/api/memory/stats?days=14", Json))!;
        Assert.Equal(10, Assert.Single(dashboard.Scopes, row => row.Scope == project).RestCount);
        Assert.Equal(1, Assert.Single(dashboard.Scopes, row => row.Scope == owner).McpCount);
        Assert.Equal(1, reads.RestCount);
        Assert.Equal(1, reads.McpCount);
        Assert.Equal(9, Assert.Single(dashboard.HotMemories, row => row.Id == active.Id).RetrievalCount);
        Assert.Equal(new string('x', 179) + "…", Assert.Single(dashboard.ColdMemories, row => row.Id == cold.Id).TextSnippet);
        Assert.True(dashboard.NeverRetrievedActiveCount >= dashboard.ColdMemories.Count);
        Assert.Equal(dashboard.Scopes.Sum(row => row.RetrievalCount), dashboard.TotalRetrievals);
        Assert.Equal(dashboard.Scopes.OrderByDescending(row => row.RetrievalCount).ThenByDescending(row => row.ActiveCount),
            dashboard.Scopes);

        Assert.True((await client.GetFromJsonAsync<ProjectKnowledgeContext>(
            "/api/context?scope=" + encoded + "&query=unmatched-" + key, Json))!.Abstained);
        Assert.True((await client.GetFromJsonAsync<ProjectKnowledgeContext>(
            "/api/context?scope=" + key + "&query=unmatched-" + key, Json))!.Abstained);
        await WaitForReadsAsync(project, 11);
        await WaitForReadsAsync(key, 3);

        dashboard = (await client.GetFromJsonAsync<MemoryStatistics>("/api/memory/stats?days=14", Json))!;
        var projectQuality = Assert.Single(dashboard.Scopes, row => row.Scope == project).RetrievalQuality;
        Assert.Equal(11, projectQuality.SampleCount);
        Assert.Equal(1, projectQuality.FilteredCount);
        Assert.Equal(10, projectQuality.UnfilteredCount);
        Assert.Equal(1, projectQuality.TruncatedCount);
        Assert.Equal(1d / 11d, projectQuality.TruncationRate);
        Assert.Equal(0, projectQuality.EmptyScopeAbstentionCount);
        Assert.Equal(1, projectQuality.EmptyFilterAbstentionCount);
        Assert.Equal(1, projectQuality.MemoryLimitAbstentionCount);
        Assert.True(projectQuality.ApproximateLatencyP50Ms <= projectQuality.ApproximateLatencyP95Ms);
        var unknownQuality = Assert.Single(dashboard.Scopes, row => row.Scope == key).RetrievalQuality;
        Assert.Equal(1, unknownQuality.FilteredCount);
        Assert.Equal(3, unknownQuality.EmptyScopeAbstentionCount);
        Assert.Equal(0, unknownQuality.EmptyFilterAbstentionCount);

        var failingScope = "fail-stats-" + key;
        var constraint = "fail_stats_" + key;
        var dataSource = services.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        await using var reject = dataSource.CreateCommand($"""
            alter table memory_workbench.mt_doc_retrievalstatistics add constraint {constraint}
            check ((data ->> 'Scope') is distinct from '{failingScope}') not valid
            """);
        await reject.ExecuteNonQueryAsync();
        try
        {
            // Only the telemetry insert fails. Both context transports still return ordinary abstentions.
            var failedWriteRead = (await client.GetFromJsonAsync<ProjectKnowledgeContext>(
                "/api/context?scope=" + failingScope, Json))!;
            Assert.True(failedWriteRead.Abstained);
            var failedMcpWriteRead = await ReadContext(mcp, failingScope);
            Assert.False(failedMcpWriteRead.IsError ?? false);
            Assert.True(failedMcpWriteRead.StructuredContent!.Value.GetProperty("abstained").GetBoolean());

            // A later queued read confirms that the writer continued after both failures.
            Assert.False((await client.GetFromJsonAsync<ProjectKnowledgeContext>(
                "/api/context?scope=" + encoded, Json))!.Abstained);
            AssertReadCounts(await WaitForReadsAsync(project, 12), 12, 10, 2);
            var afterFailure = (await client.GetFromJsonAsync<MemoryScopeSummary[]>("/api/memory/scopes", Json))!;
            Assert.DoesNotContain(afterFailure, summary => summary.Project == failingScope);
        }
        finally
        {
            await using var remove = dataSource.CreateCommand($"""
                alter table memory_workbench.mt_doc_retrievalstatistics drop constraint {constraint}
                """);
            await remove.ExecuteNonQueryAsync();
        }


        async Task<MemoryScopeSummary> WaitForReadsAsync(string scope, long count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var current = (await client.GetFromJsonAsync<MemoryScopeSummary[]>(
                    "/api/memory/scopes", Json, timeout.Token))!;
                if (current.SingleOrDefault(summary => summary.Project == scope) is { } result
                    && result.RetrievalCount >= count)
                    return result;

                await Task.Delay(50, timeout.Token);
            }
        }

        void AssertReadCounts(MemoryScopeSummary stats, long reads, long hits, long abstentions)
        {
            Assert.Equal(reads, stats.RetrievalCount);
            Assert.Equal(hits, stats.HitCount);
            Assert.Equal(abstentions, stats.AbstentionCount);
            Assert.InRange(stats.LastRetrievedAtUtc!.Value, now, DateTimeOffset.UtcNow);
        }


        AgentMemoryRecord Record(string scope, string id, MemoryLifecycle lifecycle, int seconds) =>
            AgentMemoryFactory.Create(Observation(scope, id), now.AddSeconds(seconds).AddTicks(-(now.Ticks % 10)))
                with { Lifecycle = lifecycle };

        async Task<MemoryInspectionPage> Search(string query) =>
            (await client.GetFromJsonAsync<MemoryInspectionPage>("/api/memory/search?" + query, Json))!;
    }
}
