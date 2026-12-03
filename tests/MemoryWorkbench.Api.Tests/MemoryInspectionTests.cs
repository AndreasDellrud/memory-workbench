using System.Net;
using System.Net.Http.Json;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task Inspection_rejects_oversized_search()
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync("/api/memory/search?q=" + new string('a', 257));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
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

        AgentMemoryRecord Record(string scope, string id, MemoryLifecycle lifecycle, int seconds) =>
            AgentMemoryFactory.Create(Observation(scope, id), now.AddSeconds(seconds).AddTicks(-(now.Ticks % 10)))
                with { Lifecycle = lifecycle };

        async Task<MemoryInspectionPage> Search(string query) =>
            (await client.GetFromJsonAsync<MemoryInspectionPage>("/api/memory/search?" + query, Json))!;
    }
}
