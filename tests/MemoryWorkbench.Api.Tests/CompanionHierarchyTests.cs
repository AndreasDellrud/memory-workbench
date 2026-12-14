using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MemoryWorkbench.Core;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [PostgreSqlFact]
    public async Task Companion_hierarchy_is_opt_in_and_preserves_exact_scope_provenance()
    {
        var child = "hierarchy-" + Guid.NewGuid().ToString("N");
        var parent = child + "-parent";
        var grandparent = child + "-grandparent";
        var sibling = child + "-sibling";
        var unrelated = child + "/nested";
        await using var app = HierarchyApp(child, parent, grandparent, sibling: sibling);
        using var client = AuthorizedClient(app);
        var local = QueryMemory(child, "local", "Synthetic orchard.") with { Tags = ["orchard"] };
        var inherited = QueryMemory(parent, "parent", "Synthetic orchard.") with { Tags = ["orchard"] };
        var distant = QueryMemory(grandparent, "grandparent", "Synthetic orchard.") with { Tags = ["orchard"] };
        var untagged = QueryMemory(parent, "untagged", "Synthetic orchard.");
        var finding = Candidate(parent, 0) with { SourceId = "source-parent" };
        await Store(app.Services, [finding],
            [local, inherited with { Evidence = inherited.Evidence with { SourceId = "source-parent" } },
             distant with { Evidence = distant.Evidence with { SourceId = "source-grandparent" } },
             untagged with { Evidence = untagged.Evidence with { SourceId = "source-parent" } },
             QueryMemory(unrelated, "unrelated", "Synthetic orchard."),
             QueryMemory(sibling, "sibling", "Synthetic orchard.") with { Tags = ["orchard"] }]);

        var path = "/api/context?project=" + child;
        var exact = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(child, exact.GetProperty("project").GetString());
        Assert.False(exact.TryGetProperty("inherited", out _));
        Assert.False(exact.TryGetProperty("local", out _));
        Assert.Equal(new[] { local.Id }, ContextMemoryIds(exact));
        Assert.Equal(exact.GetRawText(),
            (await client.GetFromJsonAsync<JsonElement>(path + "&includeAncestors=false")).GetRawText());

        var expanded = await client.GetFromJsonAsync<JsonElement>(path + "&includeAncestors=true");
        Assert.True(JsonElement.DeepEquals(exact, expanded.GetProperty("local")));
        var ancestors = expanded.GetProperty("inherited").EnumerateArray().ToArray();
        Assert.Collection(ancestors,
            context =>
            {
                Assert.Equal(parent, context.GetProperty("project").GetString());
                Assert.Equal(new[] { inherited.Id, untagged.Id }.Order(), ContextMemoryIds(context).Order());
                var memory = context.GetProperty("memories").EnumerateArray()
                    .Single(item => item.GetProperty("id").GetString() == inherited.Id);
                Assert.Equal(parent, memory.GetProperty("project").GetString());
                Assert.Equal(inherited.SubmittedBy, memory.GetProperty("submittedBy").GetString());
                Assert.Equal(inherited.Uncertainty, memory.GetProperty("uncertainty").GetString());
                var evidence = memory.GetProperty("evidence");
                Assert.Equal("source-parent", evidence.GetProperty("sourceId").GetString());
                Assert.Equal(inherited.Evidence.Locator, evidence.GetProperty("locator").GetString());
                var record = Assert.Single(context.GetProperty("findings").EnumerateArray());
                Assert.Equal(finding.EvidenceLink, record.GetProperty("evidenceLink").GetString());
                Assert.Equal(finding.Id, record.GetProperty("id").GetString());
                Assert.Equal("source-parent", record.GetProperty("sourceId").GetString());
            },
            context =>
            {
                Assert.Equal(grandparent, context.GetProperty("project").GetString());
                Assert.Equal(new[] { distant.Id }, ContextMemoryIds(context));
            });

        var filtered = await client.GetFromJsonAsync<JsonElement>(
            path + "&includeAncestors=true&query=orchard&tags=orchard&limit=2");
        Assert.Equal(new[] { local.Id }, ContextMemoryIds(filtered.GetProperty("local")));
        Assert.Collection(filtered.GetProperty("inherited").EnumerateArray(),
            context => AssertContext(context, 1, truncated: false, abstained: false, inherited.Id),
            context => AssertContext(context, 1, truncated: true, abstained: true));

        foreach (var project in new[] { parent, sibling, unrelated })
        {
            using var read = await client.GetAsync("/api/context?project=" + project);
            using var expandedRead = await client.GetAsync("/api/context?project=" + project + "&includeAncestors=true");
            Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, expandedRead.StatusCode);
        }
        var submission = Observation(parent, "direct-parent-write");
        using var write = await client.PostAsJsonAsync("/api/memory/submissions", submission with
        { Evidence = submission.Evidence with { SourceId = "source-parent" } }, Json);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Companion_hierarchy_traverses_empty_authorized_scopes_and_keeps_only_the_authorized_prefix()
    {
        var child = "hierarchy-" + Guid.NewGuid().ToString("N");
        var parent = child + "-parent";
        var grandparent = child + "-grandparent";
        await using var app = HierarchyApp(child, parent, grandparent);
        using var client = AuthorizedClient(app);
        var path = ContextPath(child) + "&includeAncestors=true";
        await Store(app.Services, [Candidate(grandparent, 0) with { SourceId = "source-grandparent" }], []);

        var expanded = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Collection(expanded.GetProperty("inherited").EnumerateArray(),
            context => Assert.True(context.GetProperty("abstained").GetBoolean()),
            context => Assert.Single(context.GetProperty("findings").EnumerateArray()));

        await Store(app.Services, [Candidate(grandparent, 1)], []);
        var restricted = await client.GetFromJsonAsync<JsonElement>(path);
        var remaining = Assert.Single(restricted.GetProperty("inherited").EnumerateArray());
        Assert.Equal(parent, remaining.GetProperty("project").GetString());
        Assert.DoesNotContain(grandparent, restricted.GetRawText());
    }

    [PostgreSqlFact]
    public async Task Companion_hierarchy_stops_before_an_ungranted_transit_scope()
    {
        var child = "hierarchy-" + Guid.NewGuid().ToString("N");
        var parent = child + "-parent";
        var grandparent = child + "-grandparent";
        await using var app = HierarchyApp(child, parent, grandparent, grantParent: false);
        using var client = AuthorizedClient(app);
        await Store(app.Services, [Candidate(grandparent, 0) with { SourceId = "source-grandparent" }], []);

        var context = await client.GetFromJsonAsync<JsonElement>(
            "/api/context?project=" + child + "&includeAncestors=true");
        Assert.Equal(child, context.GetProperty("local").GetProperty("project").GetString());
        Assert.Empty(context.GetProperty("inherited").EnumerateArray());
    }

    [PostgreSqlFact]
    public async Task Companion_hierarchy_checks_ancestor_sources_references_and_size_before_filtering()
    {
        foreach (var denial in new[] { "source", "candidate-reference", "memory-reference", "record-limit" })
        {
            var child = "hierarchy-" + Guid.NewGuid().ToString("N");
            var parent = child + "-parent";
            var grandparent = child + "-grandparent";
            await using var app = HierarchyApp(child, parent, grandparent);
            using var client = AuthorizedClient(app);
            var local = QueryMemory(child, "local", "Synthetic orchard.");
            var distant = QueryMemory(grandparent, "grandparent", "Synthetic orchard.");
            var allowed = QueryMemory(parent, "allowed", "Synthetic orchard.");
            allowed = allowed with { Evidence = allowed.Evidence with { SourceId = "source-parent" } };
            var hidden = QueryMemory(parent, "hidden", "Synthetic harbor.") with { Evidence = allowed.Evidence };
            var target = Candidate(child, 0);
            var candidate = Candidate(parent, 0) with { SourceId = "source-parent" };
            KnowledgeCandidate[] candidates = denial == "candidate-reference"
                ? [target, candidate with { SupersedesCandidateIds = [target.Id] }]
                : [target];
            AgentMemoryRecord[] deniedRecords = denial switch
            {
                "source" => [hidden with { Evidence = hidden.Evidence with { SourceId = "source-a" } }],
                "memory-reference" => [hidden with { RelatedMemoryId = local.Id }],
                "record-limit" => Enumerable.Range(0, 100).Select(index => QueryMemory(parent, $"overflow-{index}", hidden.Text)
                    with { Evidence = allowed.Evidence }).ToArray(),
                _ => []
            };
            await Store(app.Services, candidates,
                [local, distant with { Evidence = distant.Evidence with { SourceId = "source-grandparent" } }, allowed, .. deniedRecords]);

            var path = "/api/context?project=" + child + "&includeAncestors=true";
            foreach (var filter in new[] { "", "&query=orchard&limit=1" })
            {
                var response = await client.GetFromJsonAsync<JsonElement>(path + filter);
                Assert.Equal(new[] { local.Id }, ContextMemoryIds(response.GetProperty("local")));
                Assert.True(response.GetProperty("inherited").GetArrayLength() == 0, denial);
            }

            await Store(app.Services, [Candidate(child, 1) with { SourceId = "source-parent" }], []);
            using var deniedChild = await client.GetAsync(path + "&query=orchard&limit=1");
            Assert.Equal(HttpStatusCode.Forbidden, deniedChild.StatusCode);
            Assert.Empty(await deniedChild.Content.ReadAsStringAsync());
        }
    }

    [PostgreSqlFact]
    public async Task Companion_hierarchy_enforces_bodyless_aggregate_record_and_byte_limits()
    {
        foreach (var bytes in new[] { false, true })
        {
            var child = "hierarchy-" + Guid.NewGuid().ToString("N");
            var parent = child + "-parent";
            await using var app = HierarchyApp(child, parent, child + "-grandparent");
            using var client = AuthorizedClient(app);
            var count = bytes ? 10 : 50;
            var content = new string('x', bytes ? 12_500 : 1);
            var local = Enumerable.Range(0, count).Select(index => QueryMemory(child, $"local-{index}", content)).ToArray();
            var inherited = Enumerable.Range(0, count).Select(index =>
            {
                var record = QueryMemory(parent, $"parent-{index}", content);
                return record with { Evidence = record.Evidence with { SourceId = "source-parent" } };
            }).ToArray();
            var path = "/api/context?project=" + child;
            var added = bytes ? 3 : 1;
            await Store(app.Services, [], [.. local, .. inherited.SkipLast(added)]);
            using var below = await client.GetAsync(path + "&includeAncestors=true");
            Assert.Equal(HttpStatusCode.OK, below.StatusCode);
            await Store(app.Services, [], inherited[^added..]);
            using var boundary = await client.GetAsync(path + "&includeAncestors=true");
            if (bytes)
            {
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, boundary.StatusCode);
                Assert.Empty(await boundary.Content.ReadAsStringAsync());
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, boundary.StatusCode);
                await Store(app.Services, [Candidate(child, 0)], []);
                using var overflow = await client.GetAsync(path + "&includeAncestors=true");
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overflow.StatusCode);
                Assert.Empty(await overflow.Content.ReadAsStringAsync());
            }

            using var exact = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        }
    }

    private static CompanionApp HierarchyApp(
        string child, string parent, string grandparent, bool grantParent = true, string? sibling = null) =>
        new(project: child, configureSettings: settings =>
        {
            settings["ScopeHierarchy:0:Child"] = child;
            settings["ScopeHierarchy:0:Parent"] = parent;
            settings["ScopeHierarchy:1:Child"] = parent;
            settings["ScopeHierarchy:1:Parent"] = grandparent;
            if (sibling is not null)
            {
                settings["ScopeHierarchy:2:Child"] = sibling;
                settings["ScopeHierarchy:2:Parent"] = parent;
            }

            const string grants = "CompanionAccess:Grants:0:InheritedProjects";
            var index = 0;
            if (sibling is not null)
            {
                foreach (var other in new[] { sibling, child + "/nested" })
                {
                    settings[$"{grants}:{index}:Project"] = other;
                    settings[$"{grants}:{index}:SourceIds:0"] = "source-a";
                    index++;
                }
            }
            if (grantParent)
            {
                settings[$"{grants}:{index}:Project"] = parent;
                settings[$"{grants}:{index}:SourceIds:0"] = "source-parent";
                index++;
            }
            settings[$"{grants}:{index}:Project"] = grandparent;
            settings[$"{grants}:{index}:SourceIds:0"] = "source-grandparent";
        });
}
