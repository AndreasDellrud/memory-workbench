using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marten;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string DiscussionRevisionsPath = "/api/discussions/revisions";
    private const string DiscussionRecallPath = "/api/discussions/recall";
    private const string OtherDiscussionToken = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";

    [Fact]
    public async Task Startup_recall_failure_is_sanitized_and_does_not_prevent_serving_requests()
    {
        await using var app = new CompanionApp(configureSettings: settings =>
            settings["DiscussionRecall:WarmAtStartup"] = "true");
        await using var failing = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddScoped<DiscussionRepository>(_ => throw new InvalidOperationException("private-storage-detail"))));
        using var client = failing.CreateClient();
        using var health = await client.GetAsync("/health");
        var body = await health.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-storage-detail", body, StringComparison.Ordinal);
        using var report = JsonDocument.Parse(body);
        Assert.Equal("failed", report.RootElement.GetProperty("recallWarmupAtStartup").GetString());
    }

    [PostgreSqlFact]
    public async Task First_recall_after_restricted_restart_returns_the_surviving_revision()
    {
        var schema = "restart_" + Guid.NewGuid().ToString("N");
        try
        {
            await VerifyPopulatedRestartAsync(schema);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task VerifyPopulatedRestartAsync(string schema)
    {
        var request = SyntheticDiscussion("restart-" + Guid.NewGuid().ToString("N"));
        await using (var writer = new CompanionApp(project: request.Project, databaseSchema: schema))
        {
            using var client = AuthorizedClient(writer);
            Assert.Equal(1, (await SubmitDiscussion(client, request)).Revision);
            var blocked = request with { ThreadId = "prior", SubmissionId = "prior", Locator = "prior" };
            Assert.Equal(1, (await SubmitDiscussion(client, blocked)).Revision);

            var duplicate = request with { ThreadId = "copy", SubmissionId = "copy", Locator = "copy" };
            Assert.Equal(1, (await SubmitDiscussion(client, duplicate)).Revision);

            // More than one fetch batch of newer excluded heads must not
            // starve the surviving revision when the caller asks for one.
            for (var i = 0; i < 96; i++)
            {
                var prefix = blocked with { ThreadId = $"excluded-{i}", SubmissionId = $"excluded-{i}" };
                Assert.Equal(1, (await SubmitDiscussion(client, prefix)).Revision);
            }

            var now = DateTimeOffset.UtcNow;
            var target = AgentMemoryFactory.Create(Observation(request.Project, "target"), now) with
            {
                Lifecycle = MemoryLifecycle.Superseded,
                Evidence = new MemoryEvidence { SourceType = "fixture", SourceId = blocked.SourceId, Locator = blocked.Locator }
            };
            var owner = AgentMemoryFactory.Create(Observation(request.Project, "owner"), now) with
            {
                Kind = AgentMemoryKind.Correction,
                Authority = MemoryAuthority.OwnerCorrection,
                Lifecycle = MemoryLifecycle.Active,
                RelatedMemoryId = target.Id,
                Text = "The deployment was approved.",
                Decision = new OwnerFactDecision("deployment", FactDisposition.Transition, now, "revision", "digest", [])
            };
            await using var session = writer.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            // Store leaves first so repeated whole-ledger scans need one pass per edge.
            for (var i = 4096; i > 0; i--)
            {
                session.Insert(target with
                {
                    Id = $"replay-{i}",
                    RelatedMemoryId = i == 1 ? target.Id : $"replay-{i - 1}",
                    Text = $"Different wording {i}",
                    Evidence = target.Evidence with { Locator = $"independent-{i}" }
                });
            }
            session.Insert(target with
            {
                Id = "duplicate",
                DuplicateOfMemoryId = target.Id,
                Lifecycle = MemoryLifecycle.Duplicate,
                Text = duplicate.Summary,
                Evidence = target.Evidence with { Locator = duplicate.Locator }
            });
            session.Insert(target with { SupersededByMemoryId = owner.Id });
            session.Insert(owner);
            await session.SaveChangesAsync();
        }

        await using var restarted = new CompanionApp(project: request.Project, databaseSchema: schema,
            configureSettings: settings => settings.Remove("DiscussionRecall:WarmAtStartup"));
        using var reader = AuthorizedClient(restarted);
        var result = await RecallDiscussion(reader, new RecallRequest(request.Project, "offline queue", 1));
        var item = Assert.Single(result.Items);
        Assert.Equal(request.ThreadId, item.ThreadId);
        Assert.Equal(1, item.Revision);
        Assert.Equal(request.Summary, item.Summary);
        using var health = await reader.GetAsync("/health");
        var report = await health.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("succeeded", report.GetProperty("recallWarmupAtStartup").GetString());
    }

    [PostgreSqlFact]
    public async Task Discussion_fixture_roundtrips_and_only_current_revisions_are_recalled()
    {
        using var fixture = LoadDiscussionFixture();
        var fixtureRevision = fixture.RootElement.GetProperty("revisionRequest");
        AssertProperties(fixtureRevision, "expectedRevision", "locator", "project", "sourceId",
            "submissionId", "submittedBy", "summary", "threadId");
        var original = fixtureRevision.Deserialize<RevisionRequest>(Json)!;
        Assert.Equal("AgentOS", original.Project);
        Assert.Equal("design-01", original.ThreadId);
        Assert.Equal("discussion-01", original.Locator);
        Assert.Equal("trial", original.SourceId);
        Assert.Equal("trial-agent", original.SubmittedBy);

        var schema = "discussion_fixture_" + Guid.NewGuid().ToString("N");
        try
        {
            await using var app = new CompanionApp(project: original.Project, databaseSchema: schema,
                configureSettings: settings =>
                {
                    settings["CompanionAccess:Grants:0:Caller"] = original.SubmittedBy;
                    settings["CompanionAccess:Grants:0:SourceIds:0"] = original.SourceId;
                });
            using var writer = AuthorizedClient(app);
            using var reader = AuthorizedClient(app);

            var fixtureRecall = fixture.RootElement.GetProperty("recallRequest");
            AssertProperties(fixtureRecall, "limit", "project", "query");
            var recallRequest = fixtureRecall.Deserialize<RecallRequest>(Json)!;
            Assert.Empty((await RecallDiscussion(reader, recallRequest)).Items);

            using var submitted = await writer.PostAsync(DiscussionRevisionsPath,
                new StringContent(fixtureRevision.GetRawText(), Encoding.UTF8, "application/json"));
            using var receipt = await ReadDiscussionResponse(submitted);
            var expectedReceipt = fixture.RootElement.GetProperty("revisionResponse");
            AssertFixtureResponse(expectedReceipt, receipt.RootElement);

            using var recalled = await reader.PostAsync(DiscussionRecallPath,
                new StringContent(fixtureRecall.GetRawText(), Encoding.UTF8, "application/json"));
            using var recall = await ReadDiscussionResponse(recalled);
            var wireTimestamp = Assert.Single(recall.RootElement.GetProperty("items").EnumerateArray())
                .GetProperty("updatedAtUtc");
            var updatedAt = wireTimestamp.GetDateTimeOffset();
            Assert.Equal(TimeSpan.Zero, updatedAt.Offset);
            Assert.InRange(updatedAt, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));

            var expectedRecall = JsonNode.Parse(fixture.RootElement.GetProperty("recallResponse").GetRawText())!;
            expectedRecall["items"]![0]!["updatedAtUtc"] = wireTimestamp.GetString();
            AssertFixtureResponse(JsonSerializer.SerializeToElement(expectedRecall), recall.RootElement);

            var correction = original with
            {
                ExpectedRevision = 1, SubmissionId = "submit-02",
                Summary = "Revised trial favored a hosted relay. Network reliability remains uncertain."
            };
            Assert.Equal(2, (await SubmitDiscussion(writer, correction)).Revision);
            Assert.Empty((await RecallDiscussion(reader, recallRequest)).Items);
            var current = Assert.Single((await RecallDiscussion(reader, recallRequest with { Query = "hosted relay" })).Items);
            Assert.Equal(2, current.Revision);
            Assert.Equal(correction.Summary, current.Summary);
            Assert.Equal(expectedReceipt.Deserialize<RevisionReceipt>(Json), await SubmitDiscussion(writer, original));
            Assert.Empty((await RecallDiscussion(reader, recallRequest with { Query = "greenhouse cucumbers" })).Items);

            using var services = app.Services.CreateScope();
            var repository = services.ServiceProvider.GetRequiredService<DiscussionRepository>();
            var history = await repository.GetHistoryAsync(original.Project, original.ThreadId, default);
            Assert.Collection(history, revision =>
            {
                Assert.Equal(1, revision.Revision);
                Assert.Equal(original.Summary, revision.Summary);
                Assert.Equal(original.SubmittedBy, revision.SubmittedBy);
            }, revision =>
            {
                Assert.Equal(2, revision.Revision);
                Assert.Equal(correction.Summary, revision.Summary);
                Assert.Equal(correction.SubmittedBy, revision.SubmittedBy);
            });

            using var context = await reader.GetAsync("/api/context?project=" + original.Project);
            Assert.Equal(HttpStatusCode.OK, context.StatusCode);
            Assert.DoesNotContain("hosted relay", await context.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Discussion_recall_ranks_an_older_stronger_match_first()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        var stronger = SyntheticDiscussion(app.Project) with { Summary = "Offline queue trial. Offline queue metrics." };
        var weaker = stronger with { ThreadId = "recent", SubmissionId = "recent-submit", Summary = "The offline queue was considered." };
        await SubmitDiscussion(client, stronger);
        await SubmitDiscussion(client, weaker);

        var query = new RecallRequest(app.Project, "offline queue", 2);
        var both = (await RecallDiscussion(client, query)).Items;
        Assert.Equal(2, both.Length);
        Assert.True(both[0].UpdatedAtUtc < both[1].UpdatedAtUtc);
        Assert.Equal(new[] { stronger.ThreadId, weaker.ThreadId }, both.Select(item => item.ThreadId));
        Assert.Equal(stronger.ThreadId, Assert.Single((await RecallDiscussion(client, query with { Limit = 1 })).Items).ThreadId);
    }

    [PostgreSqlFact]
    public async Task Discussion_parallel_writes_allow_one_successor_and_replay_returns_original_receipt()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        var request = SyntheticDiscussion(app.Project);
        var createResponses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostAsJsonAsync(DiscussionRevisionsPath, request, Json)));
        foreach (var response in createResponses)
        {
            using (response)
            {
                Assert.Equal(new RevisionReceipt(app.Project, request.ThreadId, 1, request.SubmissionId),
                    await ReadDiscussionReceipt(response));
            }
        }

        RevisionRequest[] competing =
        [
            request with { ExpectedRevision = 1, SubmissionId = "candidate-a", Summary = "Trial favored a relay." },
            request with { ExpectedRevision = 1, SubmissionId = "candidate-b", Summary = "Trial favored a spool." }
        ];
        using var first = AuthorizedClient(app);
        using var second = AuthorizedClient(app);
        var responses = await Task.WhenAll(first.PostAsJsonAsync(DiscussionRevisionsPath, competing[0], Json),
            second.PostAsJsonAsync(DiscussionRevisionsPath, competing[1], Json));
        using var left = responses[0];
        using var right = responses[1];
        var success = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        var receipt = await ReadDiscussionReceipt(success);
        var winner = Assert.Single(competing, candidate => candidate.SubmissionId == receipt.SubmissionId);
        Assert.Equal(2, receipt.Revision);
        Assert.Equal(receipt, await SubmitDiscussion(client, winner));
        using var reuse = await client.PostAsJsonAsync(DiscussionRevisionsPath, winner with { Summary = "Payload changed." }, Json);
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);
        var current = Assert.Single((await RecallDiscussion(client, new RecallRequest(app.Project, "trial favored", 3))).Items);
        Assert.Equal(winner.Summary, current.Summary);
    }

    [PostgreSqlFact]
    public async Task Discussion_recall_filters_sources_and_exact_scope_before_applying_the_limit()
    {
        const string privateSource = "Source-a";
        await using var app = new CompanionApp(configureSettings: settings =>
            AddDiscussionGrant(settings, settings["CompanionAccess:Grants:0:Project"]!, "synthetic-caller", privateSource));
        using var client = AuthorizedClient(app);
        using var privateClient = AuthorizedClient(app);
        privateClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OtherDiscussionToken);
        var visible = SyntheticDiscussion(app.Project);
        await SubmitDiscussion(client, visible);
        await SubmitDiscussion(privateClient, visible with
        {
            SourceId = privateSource, ThreadId = "private-thread", SubmissionId = "private-submit",
            Summary = "Offline queue trial. Offline queue measurements. Private synthetic figures."
        });

        await using var otherApp = new CompanionApp(project: app.Project.ToUpperInvariant());
        using var otherClient = AuthorizedClient(otherApp);
        await SubmitDiscussion(otherClient, visible with
        {
            Project = otherApp.Project, ThreadId = "other-scope-thread",
            Summary = "Offline queue trial. Offline queue measurements. Separate synthetic figures."
        });

        var query = new RecallRequest(app.Project, "offline queue", 1);
        Assert.Equal(visible.ThreadId, Assert.Single((await RecallDiscussion(client, query)).Items).ThreadId);
        Assert.Equal("private-thread", Assert.Single((await RecallDiscussion(privateClient, query)).Items).ThreadId);
        using var denied = await client.PostAsJsonAsync(DiscussionRecallPath, query with { Project = otherApp.Project }, Json);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var deniedUpdate = await client.PostAsJsonAsync(DiscussionRevisionsPath,
            visible with { ThreadId = "private-thread", SubmissionId = "attempt", ExpectedRevision = 1 }, Json);
        Assert.Equal(HttpStatusCode.Forbidden, deniedUpdate.StatusCode);
        using var deniedReplay = await client.PostAsJsonAsync(DiscussionRevisionsPath,
            visible with { ThreadId = "private-thread", SubmissionId = "private-submit" }, Json);
        Assert.Equal(HttpStatusCode.Forbidden, deniedReplay.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Discussion_revisions_and_replays_cannot_take_over_another_callers_thread()
    {
        await using var app = new CompanionApp(configureSettings: settings =>
            AddDiscussionGrant(settings, settings["CompanionAccess:Grants:0:Project"]!, "other-caller", "source-a"));
        using var writer = AuthorizedClient(app);
        using var other = AuthorizedClient(app);
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OtherDiscussionToken);
        var request = SyntheticDiscussion(app.Project);
        var receipt = await SubmitDiscussion(writer, request);

        RevisionRequest[] otherCallerAttempts =
        [
            request,
            request with { SubmittedBy = "other-caller" },
            request with { SubmittedBy = "other-caller", ExpectedRevision = 1, SubmissionId = "takeover" }
        ];
        foreach (var attempt in otherCallerAttempts)
        {
            using var response = await other.PostAsJsonAsync(DiscussionRevisionsPath, attempt, Json);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        RevisionRequest[] outOfGrantAttempts =
        [
            request with { SourceId = "source-b", SubmissionId = "wrong-source" },
            request with { Project = app.Project.ToUpperInvariant(), SubmissionId = "wrong-scope" }
        ];
        foreach (var attempt in outOfGrantAttempts)
        {
            using var response = await writer.PostAsJsonAsync(DiscussionRevisionsPath, attempt, Json);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.Equal(receipt, await SubmitDiscussion(writer, request));
        var current = Assert.Single((await RecallDiscussion(writer, new RecallRequest(app.Project, "offline queue", 1))).Items);
        Assert.Equal(1, current.Revision);
    }

    [Fact]
    public async Task Discussion_endpoints_reject_bad_authentication_and_malformed_requests()
    {
        await using var app = new CompanionApp();
        using var anonymous = app.CreateClient();
        using var client = AuthorizedClient(app);
        var revision = SyntheticDiscussion(app.Project);
        var recall = new RecallRequest(app.Project, "offline queue", 1);

        using var anonymousWrite = await anonymous.PostAsJsonAsync(DiscussionRevisionsPath, revision, Json);
        using var anonymousRead = await anonymous.PostAsJsonAsync(DiscussionRecallPath, recall, Json);
        foreach (var response in new[] { anonymousWrite, anonymousRead })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            AssertDiscussionHeaders(response);
        }

        var cases = new (string Path, object Body)[]
        {
            (DiscussionRevisionsPath, revision with { SourceId = "" }),
            (DiscussionRevisionsPath, revision with { Locator = "" }),
            (DiscussionRevisionsPath, revision with { Summary = new string('x', 1201) }),
            (DiscussionRevisionsPath, revision with { Summary = "" }),
            (DiscussionRevisionsPath, revision with { ExpectedRevision = -1 }),
            (DiscussionRevisionsPath, new { revision.Project, revision.ThreadId, revision.ExpectedRevision,
                revision.SubmissionId, revision.Summary, revision.SubmittedBy }),
            (DiscussionRevisionsPath, new { revision.Project, revision.ThreadId, revision.ExpectedRevision,
                revision.SubmissionId, revision.Summary, revision.SourceId, revision.Locator, revision.SubmittedBy,
                rawChat = "Synthetic placeholder only." }),
            (DiscussionRecallPath, recall with { Query = "" }),
            (DiscussionRecallPath, recall with { Query = new string('x', 501) }),
            (DiscussionRecallPath, recall with { Limit = 0 }),
            (DiscussionRecallPath, recall with { Limit = 4 }),
            (DiscussionRecallPath, new { project = app.Project, query = recall.Query }),
            (DiscussionRecallPath, new { recall.Project, recall.Query, limit = "1" }),
            (DiscussionRecallPath, new { recall.Project, recall.Query, recall.Limit, sourceId = "foreign" }),
            (DiscussionRecallPath + "?project=other", recall)
        };

        foreach (var (path, body) in cases)
        {
            using var response = await client.PostAsJsonAsync(path, body, Json);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            AssertDiscussionHeaders(response);
        }

        var revisionJson = JsonSerializer.Serialize(revision, Json);
        using var ambiguous = await client.PostAsync(DiscussionRevisionsPath, new StringContent(
            "{\"SourceId\":\"foreign\"," + revisionJson[1..], Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
    }

    private static JsonDocument LoadDiscussionFixture() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "discussions-v1.json")));

    private static RevisionRequest SyntheticDiscussion(string project) =>
        new(project, "trial-thread", 0, "original-submit", "The trial favored an offline queue.", "source-a", "synthetic-locator", "synthetic-caller");

    private static void AddDiscussionGrant(Dictionary<string, string?> settings, string project, string caller, string source)
    {
        settings["CompanionAccess:Grants:1:Caller"] = caller;
        settings["CompanionAccess:Grants:1:Project"] = project;
        settings["CompanionAccess:Grants:1:SourceIds:0"] = source;
        settings["CompanionAccess:Grants:1:TokenSha256"] =
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OtherDiscussionToken)));
    }

    private static async Task<RevisionReceipt> SubmitDiscussion(HttpClient client, RevisionRequest revision)
    {
        using var response = await client.PostAsJsonAsync(DiscussionRevisionsPath, revision, Json);
        return await ReadDiscussionReceipt(response);
    }

    private static async Task<RecallResult> RecallDiscussion(HttpClient client, RecallRequest request)
    {
        using var response = await client.PostAsJsonAsync(DiscussionRecallPath, request, Json);
        using var document = await ReadDiscussionResponse(response);
        var root = document.RootElement;
        AssertProperties(root, "items", "project");
        foreach (var item in root.GetProperty("items").EnumerateArray())
        {
            AssertProperties(item, "locator", "reason", "revision", "sourceId", "summary", "threadId", "updatedAtUtc");
        }
        var recall = root.Deserialize<RecallResult>(Json)!;
        Assert.Equal(request.Project, recall.Project);
        return recall;
    }

    private static async Task<RevisionReceipt> ReadDiscussionReceipt(HttpResponseMessage response)
    {
        using var document = await ReadDiscussionResponse(response);
        var root = document.RootElement;
        AssertProperties(root, "project", "revision", "submissionId", "threadId");
        return root.Deserialize<RevisionReceipt>(Json)!;
    }

    private static async Task<JsonDocument> ReadDiscussionResponse(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertDiscussionHeaders(response);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
    }

    private static void AssertFixtureResponse(JsonElement expected, JsonElement actual) =>
        Assert.True(JsonElement.DeepEquals(expected, actual), $"Expected {expected.GetRawText()}, received {actual.GetRawText()}.");

    private static void AssertProperties(JsonElement element, params string[] expectedNames) =>
        Assert.Equal(expectedNames, element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

    private static void AssertDiscussionHeaders(HttpResponseMessage response)
    {
        Assert.Equal(CompanionAccess.ContractVersion, Assert.Single(response.Headers.GetValues("Memory-Workbench-Contract")));
        Assert.True(response.Headers.CacheControl!.NoStore);
    }

    private sealed record RevisionRequest(string Project, string ThreadId, int ExpectedRevision, string SubmissionId,
        string Summary, string SourceId, string Locator, string SubmittedBy);

    private sealed record RevisionReceipt(string Project, string ThreadId, int Revision, string SubmissionId);

    private sealed record RecallRequest(string Project, string Query, int Limit);

    private sealed record RecallResult(string Project, RecallItem[] Items);

    private sealed record RecallItem(string ThreadId, int Revision, string Summary, string SourceId, string Locator,
        DateTimeOffset UpdatedAtUtc, string Reason);
}
