using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Core;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("/api/context?project=synthetic&query=")]
    [InlineData("/api/context?project=synthetic&query=%20")]
    [InlineData("/api/context?project=synthetic&query=foo%00bar")]
    [InlineData("/api/context?project=synthetic&query=foo%E2%80%8Bbar")] // Zero-width space.
    [InlineData("/api/context?project=synthetic&query=foo%E2%80%A8bar")] // Line separator.
    [InlineData("/api/context?project=synthetic&limit=0")]
    [InlineData("/api/context?project=synthetic&limit=51")]
    [InlineData("/api/context?project=synthetic&limit=1.5")]
    [InlineData("/api/context?project=synthetic&tags=bad%20slug")]
    [InlineData("/api/context?project=synthetic&tags=a,b,c,d,e,f")]
    [InlineData("/api/memory/search?tags=bad%20slug")]
    [InlineData("/api/memory/search?tags=a,b,c,d,e,f")]
    public async Task Rest_rejects_invalid_context_and_tag_filters_before_reading_storage(string path)
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Rest_and_mcp_reject_overlength_queries_and_tags()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        using var invalidQuery = await http.GetAsync(ContextPath("synthetic", new string('q', 201)));
        using var invalidTag = await http.GetAsync("/api/memory/search?tags=" + new string('t', 33));
        Assert.Equal(HttpStatusCode.BadRequest, invalidQuery.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidTag.StatusCode);

        await using var client = await ConnectMcp(http);
        foreach (var filter in new (string Name, object Value)[]
        {
            ("query", new string('q', 201)), ("limit", 51), ("tags", new[] { "bad slug" })
        })
        {
            var result = await client.CallToolAsync("get_project_context", new Dictionary<string, object?>
            {
                ["project"] = "synthetic",
                [filter.Name] = filter.Value
            });
            Assert.True(result.IsError);
            Assert.Null(result.StructuredContent);
        }
    }

    [PostgreSqlFact]
    public async Task Rest_and_mcp_count_emoji_as_single_query_characters()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        await using var mcp = await ConnectMcp(http);
        var project = $"scope/Unicode-{Guid.NewGuid():N}";
        var boundary = string.Concat(Enumerable.Repeat("😀", 200));
        var memory = QueryMemory(project, "emoji", boundary);
        await Store(app.Services, [], [memory]);

        var validRest = await http.GetFromJsonAsync<JsonElement>(ContextPath(project, boundary));
        AssertContext(validRest, 1, truncated: false, abstained: false, memory.Id);
        using var invalidRest = await http.GetAsync(ContextPath(project, boundary + "😀"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidRest.StatusCode);

        var arguments = new Dictionary<string, object?> { ["project"] = project, ["query"] = boundary };
        var validMcp = await mcp.CallToolAsync("get_project_context", arguments);
        Assert.False(validMcp.IsError ?? false);
        AssertContext(validMcp.StructuredContent!.Value, 1, truncated: false, abstained: false, memory.Id);
        foreach (var invalid in new[] { boundary + "😀", "foo\u200bbar", "foo\u2028bar" })
        {
            arguments["query"] = invalid;
            var invalidMcp = await mcp.CallToolAsync("get_project_context", arguments);
            Assert.True(invalidMcp.IsError);
            Assert.Null(invalidMcp.StructuredContent);
        }
    }

    [PostgreSqlFact]
    public async Task Ranked_rest_context_limits_stemmed_hits_and_records_only_returned_memories()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        var project = $"scope/Rank-{Guid.NewGuid():N}";
        var strong = QueryMemory(project, "strong", "The workers deployed. They deployed again.");
        var weak = QueryMemory(project, "weak", "A worker deployed.", seconds: 60);
        var other = QueryMemory(project + "-other", "other", strong.Text);
        var caseVariant = QueryMemory(project.ToLowerInvariant(), "different-case", strong.Text);
        var pending = QueryMemory(project, "pending", strong.Text) with { Lifecycle = MemoryLifecycle.Pending };
        var unrelated = QueryMemory(project, "unrelated", "The orchestration is pending.");
        await Store(app.Services, [], [strong, weak, other, caseVariant, pending, unrelated]);

        // Neither text contains the raw search term. The older match has higher text rank.
        var ranked = await http.GetFromJsonAsync<JsonElement>(ContextPath(project, "deploying", limit: 1));
        AssertContext(ranked, 2, truncated: true, abstained: false, strong.Id);

        var empty = await http.GetFromJsonAsync<JsonElement>(ContextPath(project, "unmatched-phrase", limit: 1));
        AssertContext(empty, 0, truncated: false, abstained: true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var page = await http.GetFromJsonAsync<JsonElement>(
                "/api/memory/search?scope=" + Uri.EscapeDataString(project), timeout.Token);
            var items = page.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(4, items.Length);
            if (items.Single(item => item.GetProperty("id").GetString() == strong.Id)
                   .GetProperty("retrievalCount").GetInt64() == 1)
            {
                Assert.All(items, item => Assert.Equal(item.GetProperty("id").GetString() == strong.Id ? 1L : 0L,
                    item.GetProperty("retrievalCount").GetInt64()));
                break;
            }

            await Task.Delay(50, timeout.Token);
        }

        var unfiltered = await http.GetFromJsonAsync<JsonElement>(ContextPath(project));
        Assert.False(unfiltered.GetProperty("truncated").GetBoolean());
        Assert.Equal(3, unfiltered.GetProperty("totalAvailableCount").GetInt64());
        Assert.Equal(new[] { strong.Id, weak.Id, unrelated.Id }.Order(), ContextMemoryIds(unfiltered).Order());
    }

    [PostgreSqlFact]
    public async Task Context_caps_matching_memory_buckets_together_and_breaks_rank_ties_deterministically()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        var project = $"scope/Ties-{Guid.NewGuid():N}";
        var first = QueryMemory(project, "first", "The workers deployed.") with { Tags = ["ops"] };
        var second = QueryMemory(project, "second", first.Text) with { Tags = ["ops"] };
        var historical = QueryMemory(project, "historical", first.Text, seconds: 60) with
        {
            Lifecycle = MemoryLifecycle.Superseded,
            Tags = ["ops"]
        };
        var finding = Candidate(project, 1);
        await Store(app.Services, [finding], [second, historical, first]);

        var limitOnlyPath = ContextPath(project, limit: 1);
        var limitOnly = await http.GetFromJsonAsync<JsonElement>(limitOnlyPath);
        AssertNewestOnly(limitOnly);
        Assert.Equal(finding.Id, Assert.Single(limitOnly.GetProperty("findings").EnumerateArray()).GetProperty("id").GetString());

        foreach (var tags in new[] { "&tags=OPS", "&tag=OPS" })
        {
            var tagged = await http.GetFromJsonAsync<JsonElement>(limitOnlyPath + tags);
            AssertNewestOnly(tagged);
            Assert.Empty(tagged.GetProperty("findings").EnumerateArray());
        }

        var path = ContextPath(project, "deploying", limit: 3);
        var full = await http.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(3, full.GetProperty("totalAvailableCount").GetInt64());
        Assert.False(full.GetProperty("truncated").GetBoolean());
        Assert.Empty(full.GetProperty("findings").EnumerateArray());
        var ordered = ContextMemoryIds(full).ToArray();
        Assert.Equal(new[] { first.Id, second.Id }.Order(), ordered.Order());
        Assert.Equal(historical.Id, Assert.Single(full.GetProperty("supersededMemories").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(ordered, ContextMemoryIds(await http.GetFromJsonAsync<JsonElement>(path)));

        void AssertNewestOnly(JsonElement context)
        {
            Assert.Equal(3, context.GetProperty("totalAvailableCount").GetInt64());
            Assert.True(context.GetProperty("truncated").GetBoolean());
            Assert.Empty(ContextMemoryIds(context));
            var selected = Assert.Single(context.GetProperty("supersededMemories").EnumerateArray());
            Assert.Equal(historical.Id, selected.GetProperty("id").GetString());
        }
    }

    [PostgreSqlFact]
    public async Task Rest_context_matches_literal_identifiers_and_escapes_like_metacharacters()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        var project = $"scope/Identifiers-{Guid.NewGuid():N}";
        var code = QueryMemory(project, "code", "Status ASPIRE0100 with no whitespace boundary after the requested code.");
        var ip = QueryMemory(project, "ip", "The endpoint 10.40.0.200 responds.");
        var umask = QueryMemory(project, "umask", "The umask 0022 is configured.");
        var literal = QueryMemory(project, "literal", @"The exact delimiters are %_\.");
        var decoy = QueryMemory(project, "decoy", "The exact delimiters are any two characters.");
        await Store(app.Services, [], [code, ip, umask, literal, decoy]);

        foreach (var (query, expected) in new[] { ("aspire010", code), ("10.40.0.20", ip), ("UMASK 0022", umask), (@"%_\", literal) })
        {
            var context = await http.GetFromJsonAsync<JsonElement>(ContextPath(project, query));
            AssertContext(context, 1, truncated: false, abstained: false, expected.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Observation_tags_round_trip_apply_intersection_and_allow_legacy_records()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        await using var mcp = await ConnectMcp(http);
        var project = $"scope/Tags-{Guid.NewGuid():N}";
        var arguments = new Dictionary<string, object?>
        {
            ["project"] = project,
            ["submissionId"] = "tagged",
            ["text"] = "Tagged architecture rationale for the deployment pipeline.",
            ["submittedBy"] = "synthetic-agent",
            ["sourceType"] = "synthetic",
            ["sourceId"] = "source-a",
            ["locator"] = "turn/1",
            ["tags"] = new[] { " OPS ", "Postgres.15", "ops" }
        };
        var submission = await mcp.CallToolAsync("submit_memory_observation", arguments);
        Assert.False(submission.IsError ?? false);
        var tagged = submission.StructuredContent!.Value.GetProperty("memory");
        var taggedId = tagged.GetProperty("id").GetString()!;
        Assert.Equal(new[] { "ops", "postgres.15" }, ReadTags(tagged).Order());

        arguments["tags"] = new[] { "postgres.15", "ops" };
        var retry = await mcp.CallToolAsync("submit_memory_observation", arguments);
        Assert.False(retry.IsError ?? false);
        Assert.False(retry.StructuredContent!.Value.GetProperty("created").GetBoolean());

        arguments["tags"] = new[] { "ops" };
        Assert.True((await mcp.CallToolAsync("submit_memory_observation", arguments)).IsError);
        arguments["tags"] = new[] { "bad slug" };
        Assert.True((await mcp.CallToolAsync("submit_memory_observation", arguments)).IsError);
        arguments["tags"] = new[] { "a", "b", "c", "d", "e", "f" };
        Assert.True((await mcp.CallToolAsync("submit_memory_observation", arguments)).IsError);

        var missing = QueryMemory(project, "legacy-missing", "Legacy documentation about the deployment pipeline.");
        var nullTags = QueryMemory(project, "legacy-null", "Legacy guidance on the deployment pipeline.");
        using var services = app.Services.CreateScope();
        var store = services.ServiceProvider.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var record = (await session.LoadAsync<AgentMemoryRecord>(taggedId))!;
            session.Store(record with { Lifecycle = MemoryLifecycle.Active }, missing, nullTags);
            await session.SaveChangesAsync();
        }

        // Emulate real pre-tags rows, including JSON null from earlier serializers.
        var dataSource = services.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        await using (var legacy = dataSource.CreateCommand("""
            update memory_workbench.mt_doc_agentmemoryrecord
            set data = case when id = @missing then data - 'Tags' - 'tags'
                else jsonb_set(data - 'tags', '{Tags}', 'null'::jsonb) end
            where id in (@missing, @null_id)
            """))
        {
            legacy.Parameters.AddWithValue("missing", missing.Id);
            legacy.Parameters.AddWithValue("null_id", nullTags.Id);
            Assert.Equal(2, await legacy.ExecuteNonQueryAsync());
        }

        var detail = await http.GetFromJsonAsync<JsonElement>("/api/memory/" + taggedId);
        Assert.Equal(new[] { "ops", "postgres.15" }, ReadTags(detail).Order());

        var scope = Uri.EscapeDataString(project);
        var both = await http.GetFromJsonAsync<JsonElement>($"/api/memory/search?scope={scope}&tags=Ops&tags=POSTGRES.15");
        Assert.Equal(taggedId, Assert.Single(both.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        var noIntersection = await http.GetFromJsonAsync<JsonElement>($"/api/memory/search?scope={scope}&tags=ops,missing");
        Assert.Empty(noIntersection.GetProperty("items").EnumerateArray());

        var unfiltered = await http.GetFromJsonAsync<JsonElement>(ContextPath(project, "deployments"));
        Assert.Equal(new[] { taggedId, missing.Id, nullTags.Id }.Order(), ContextMemoryIds(unfiltered).Order());
        foreach (var record in unfiltered.GetProperty("memories").EnumerateArray()
                     .Where(record => record.GetProperty("id").GetString() != taggedId))
            Assert.Empty(ReadTags(record));

        var filtered = await mcp.CallToolAsync("get_project_context", new Dictionary<string, object?>
        {
            ["project"] = project, ["query"] = "deployments", ["limit"] = 1, ["tags"] = new[] { "OPS", " postgres.15 " }
        });
        Assert.False(filtered.IsError ?? false);
        AssertContext(filtered.StructuredContent!.Value, 1, truncated: false, abstained: false, taggedId);

        var filteredRest = await http.GetFromJsonAsync<JsonElement>(
            ContextPath(project, "deployments", tags: "OPS,postgres.15"));
        AssertContext(filteredRest, 1, truncated: false, abstained: false, taggedId);
    }

    [PostgreSqlFact]
    public async Task Companion_filters_cannot_hide_unauthorized_sources_or_scope_overflow()
    {
        await using var app = McpApp();
        using var http = AuthorizedClient(app);
        await using var mcp = await ConnectMcp(http);
        var allowed = QueryMemory(app.Project, "allowed", "Unique requested text.");
        var forbidden = QueryMemory(app.Project, "foreign-source", "Unrelated private text.") with
        {
            Evidence = new MemoryEvidence { SourceId = "sentinel-private-source", SourceType = "synthetic", Locator = "turn/1" }
        };
        var path = ContextPath(app.Project, "requested", limit: 1);
        var arguments = new Dictionary<string, object?>
        {
            ["project"] = app.Project, ["query"] = "requested", ["limit"] = 1
        };
        await Store(app.Services, [], [allowed]);
        AssertContext(await http.GetFromJsonAsync<JsonElement>(path), 1, truncated: false, abstained: false, allowed.Id);
        var allowedMcp = await mcp.CallToolAsync("get_project_context", arguments);
        Assert.False(allowedMcp.IsError ?? false);
        AssertContext(allowedMcp.StructuredContent!.Value, 1, truncated: false, abstained: false, allowed.Id);

        await Store(app.Services, [], [forbidden]);
        using var denied = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(await denied.Content.ReadAsStringAsync());
        AssertDenied(await mcp.CallToolAsync("get_project_context", arguments), "403");

        await Store(app.Services, [], [forbidden with { Evidence = allowed.Evidence },
            .. Enumerable.Range(0, 99).Select(index => QueryMemory(app.Project, $"overflow-{index}", "Unrelated text."))]);
        using var overflow = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overflow.StatusCode);
        Assert.Empty(await overflow.Content.ReadAsStringAsync());
        AssertDenied(await mcp.CallToolAsync("get_project_context", arguments), "413");
    }

    private static AgentMemoryRecord QueryMemory(string project, string id, string text, int seconds = 0) =>
        AgentMemoryFactory.Create(Observation(project, id) with { Text = text },
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(seconds))
        with { Lifecycle = MemoryLifecycle.Active };

    private static string ContextPath(string scope, string? query = null, int? limit = null, string? tags = null) =>
        "/api/context?scope=" + Uri.EscapeDataString(scope)
        + (query is null ? "" : "&query=" + Uri.EscapeDataString(query))
        + (limit is null ? "" : "&limit=" + limit)
        + (tags is null ? "" : "&tags=" + Uri.EscapeDataString(tags));

    private static IEnumerable<string> ContextMemoryIds(JsonElement context) =>
        context.GetProperty("memories").EnumerateArray().Select(record => record.GetProperty("id").GetString()!);

    private static IEnumerable<string> ReadTags(JsonElement record) =>
        record.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()!);

    private static void AssertContext(JsonElement context, long total, bool truncated, bool abstained, params string[] memoryIds)
    {
        Assert.Equal(total, context.GetProperty("totalAvailableCount").GetInt64());
        Assert.Equal(truncated, context.GetProperty("truncated").GetBoolean());
        Assert.Equal(abstained, context.GetProperty("abstained").GetBoolean());
        Assert.Equal(memoryIds, ContextMemoryIds(context));
    }
}
