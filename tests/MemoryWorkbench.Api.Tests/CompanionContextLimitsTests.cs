using System.Net;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [PostgreSqlTheory]
    [InlineData(100, 0, HttpStatusCode.OK)]
    [InlineData(0, 100, HttpStatusCode.OK)]
    [InlineData(50, 50, HttpStatusCode.OK)]
    [InlineData(101, 0, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(0, 101, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(50, 51, HttpStatusCode.RequestEntityTooLarge)]
    public async Task Context_record_limit_counts_current_and_historical_records_together(
        int candidateCount, int memoryCount, HttpStatusCode expected)
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var scope = app.Services.CreateScope();
        var candidates = Enumerable.Range(0, candidateCount).Select(index => Candidate(app.Project, index)).ToArray();
        var memories = Enumerable.Range(0, memoryCount).Select(index => Memory(app.Project, index)).ToArray();
        await Store(scope.ServiceProvider, candidates, memories);

        using var result = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(expected, result.StatusCode);
        if (expected == HttpStatusCode.RequestEntityTooLarge)
        {
            Assert.Equal("", await result.Content.ReadAsStringAsync());
        }
        else
        {
            using var json = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync());
            Assert.Equal(candidateCount, json.RootElement.GetProperty("findings").GetArrayLength());
            Assert.Equal(memoryCount,
                json.RootElement.GetProperty("memories").GetArrayLength()
                + json.RootElement.GetProperty("supersededMemories").GetArrayLength());
            Assert.False(json.RootElement.GetProperty("abstained").GetBoolean());
        }
    }

    [PostgreSqlFact]
    public async Task Scoped_repository_limits_are_optional_and_do_not_truncate_standalone_reads()
    {
        await using var app = new CompanionApp();
        using var scope = app.Services.CreateScope();
        await Store(scope.ServiceProvider,
            Enumerable.Range(0, 103).Select(index => Candidate(app.Project, index)).ToArray(),
            Enumerable.Range(0, 103).Select(index => Memory(app.Project, index)).ToArray());
        var candidates = scope.ServiceProvider.GetRequiredService<WorkbenchRepository>();
        var memories = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        Assert.Equal(101, (await candidates.GetCandidatesForProjectAsync(app.Project, default, 101)).Count);
        Assert.Equal(101, (await memories.GetForProjectAsync(app.Project, default, 101)).Count);
        Assert.Equal(103, (await candidates.GetCandidatesForProjectAsync(app.Project, default)).Count);
        Assert.Equal(103, (await memories.GetForProjectAsync(app.Project, default)).Count);
        Assert.Empty(await candidates.GetCandidatesForProjectAsync("other-" + app.Project, default, 101));
        Assert.Empty(await memories.GetForProjectAsync("other-" + app.Project, default, 101));
    }

    [PostgreSqlFact]
    public async Task Serialized_context_allows_exact_byte_limit_and_denies_one_more_without_content()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var scope = app.Services.CreateScope();
        var options = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var composer = new ProjectContextComposer();
        var memories = Enumerable.Range(0, 20).Select(index => Memory(app.Project, index) with { Text = "" })
            .OrderBy(memory => memory.Id, StringComparer.Ordinal).ToArray();
        var baseBytes = JsonSerializer.SerializeToUtf8Bytes(composer.Compose(app.Project, [], memories), options).Length;
        var remainingBytes = CompanionAccess.MaximumContextBytes - baseBytes;
        for (var index = 0; index < memories.Length && remainingBytes > 0; index++)
        {
            var padding = Math.Min(16_000, remainingBytes);
            memories[index] = memories[index] with { Text = new string('x', padding) };
            remainingBytes -= padding;
        }
        Assert.Equal(0, remainingBytes);
        var expected = JsonSerializer.SerializeToUtf8Bytes(composer.Compose(app.Project, [], memories), options);
        Assert.Equal(CompanionAccess.MaximumContextBytes, expected.Length);
        await Store(scope.ServiceProvider, [], memories);
        using var atLimit = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);
        Assert.Equal(expected, await atLimit.Content.ReadAsByteArrayAsync());

        memories[^1] = memories[^1] with { Text = memories[^1].Text + "x" };
        await Store(scope.ServiceProvider, [], [memories[^1]]);
        using var tooLarge = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal("", await tooLarge.Content.ReadAsStringAsync());
    }

    [PostgreSqlFact]
    public async Task Non_ASCII_current_and_historical_text_uses_serialized_UTF8_budget_not_character_count()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var scope = app.Services.CreateScope();
        var memories = Enumerable.Range(0, 12)
            .Select(index => Memory(app.Project, index) with { Text = new string('界', 9000) }).ToArray();
        var options = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var context = new ProjectContextComposer().Compose(app.Project, [], memories);
        Assert.Equal(6, context.Memories.Count);
        Assert.Equal(6, context.SupersededMemories.Count);
        Assert.True(memories.Sum(memory => memory.Text.Length) < CompanionAccess.MaximumContextBytes);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(context, options).Length > CompanionAccess.MaximumContextBytes);
        await Store(scope.ServiceProvider, [], memories);
        using var tooLarge = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal("", await tooLarge.Content.ReadAsStringAsync());
    }

    private static AgentMemoryRecord Memory(string project, int index) =>
        AgentMemoryFactory.Create(Observation(project, $"limit-{index:D3}"), DateTimeOffset.UnixEpoch) with
        {
            Lifecycle = index % 2 == 0 ? MemoryLifecycle.Active : MemoryLifecycle.Superseded
        };

    private static KnowledgeCandidate Candidate(string project, int index) => new()
    {
        Id = $"{project}-candidate-{index}", ArchiveId = project, SourceId = "source-a",
        Project = project, SourceFormat = "synthetic", SourceRecordId = $"turn-{index}", SourceSequence = index,
        Actor = "synthetic-caller", Category = CandidateCategory.Assertion, Text = "Synthetic rationale.",
        EvidenceLink = $"/api/sources/{project}/evidence/turn-{index}", EvidenceRecordIds = [$"turn-{index}"],
        SupersedesCandidateIds = [], SupersededByCandidateIds = [], Validity = ClaimValidity.CurrentInSource,
        EvidenceLevel = EvidenceLevel.SourceAssertion, ReviewDecision = ReviewDecision.Accepted
    };

    private static async Task Store(IServiceProvider services, KnowledgeCandidate[] candidates, AgentMemoryRecord[] memories)
    {
        await using var session = services.GetRequiredService<IDocumentStore>().LightweightSession();
        foreach (var candidate in candidates)
        {
            session.Store(candidate);
        }
        foreach (var memory in memories)
        {
            _ = await session.LoadAsync<AgentMemoryRecord>(memory.Id);
            session.Store(memory);
        }
        await session.SaveChangesAsync();
    }
}
