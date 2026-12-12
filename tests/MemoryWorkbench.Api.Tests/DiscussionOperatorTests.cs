using System.Net;
using System.Net.Http.Json;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string DiscussionOperatorPath = "/api/discussions/operator/";

    [Theory]
    [InlineData("inspect")]
    [InlineData("recall")]
    [InlineData("correct")]
    [InlineData("retire")]
    [InlineData("forget")]
    public async Task Companion_credentials_do_not_confer_discussion_operator_authority(string action)
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        using var response = await client.PostAsJsonAsync(DiscussionOperatorPath + action,
            new { app.Project, threadId = "synthetic" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertDiscussionHeaders(response);
    }

    [Fact]
    public async Task Browser_discussion_controls_require_local_host_and_antiforgery()
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var client = app.CreateClient();
        using var noCookies = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var token = await GetOperatorTokenAsync(client);
        var route = DiscussionOperatorPath + "forget";
        var payload = new { project = "Synthetic", threadId = "trial", expectedRevision = 1, expectedRetired = false, confirmThreadId = "trial" };
        using var cookieOnly = await client.PostAsJsonAsync(route, payload);
        using var headerOnly = await PostScopeChangeAsync(noCookies, route, payload, token);
        Assert.Equal(HttpStatusCode.BadRequest, cookieOnly.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, headerOnly.StatusCode);
        Assert.Contains("antiforgery", await cookieOnly.Content.ReadAsStringAsync());
        Assert.Contains("antiforgery", await headerOnly.Content.ReadAsStringAsync());

        using var wrongConfirmation = await PostScopeChangeAsync(client, route, payload with { confirmThreadId = "Trial" }, token);
        Assert.Equal(HttpStatusCode.BadRequest, wrongConfirmation.StatusCode);
        Assert.Contains("confirmThreadId", await wrongConfirmation.Content.ReadAsStringAsync());

        using var untrustedHost = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://rebound.example") });
        using var denied = await PostScopeChangeAsync(untrustedHost, route, payload, await GetOperatorTokenAsync(untrustedHost));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Recall_abstains_on_both_paths_while_a_writer_holds_the_thread_lock()
    {
        await using var companion = new CompanionApp();
        using var producer = AuthorizedClient(companion);
        await using var standalone = new StandaloneApp();
        await using var owner = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var browser = owner.CreateClient();
        var token = await GetOperatorTokenAsync(browser);
        var original = SyntheticDiscussion(companion.Project) with { Summary = "Papaya growing notes." };
        await SubmitDiscussion(producer, original);
        var query = new RecallRequest(original.Project, "papaya", 1);

        async Task<RecallResult> Recall(bool restricted)
        {
            if (restricted) return await RecallDiscussion(producer, query);
            using var response = await PostScopeChangeAsync(browser, DiscussionOperatorPath + "recall", query, token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<RecallResult>(Json))!;
        }

        Assert.Single((await Recall(true)).Items);
        Assert.Single((await Recall(false)).Items);
        var source = companion.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select pg_try_advisory_xact_lock(@namespace, hashtext(head.id))
            from memory_workbench.mt_doc_discussionthreadhead head
            join memory_workbench.mt_doc_discussionrevision revision on revision.id = head.data ->> 'RevisionId'
            where head.data ->> 'Project' = @project and revision.data ->> 'ThreadId' = @thread
            """;
        command.Parameters.AddWithValue("namespace", 0x4D574202);
        command.Parameters.AddWithValue("project", original.Project);
        command.Parameters.AddWithValue("thread", original.ThreadId);
        Assert.True(await command.ExecuteScalarAsync() is true);

        foreach (var restricted in new[] { true, false })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Empty((await Recall(restricted).WaitAsync(TimeSpan.FromSeconds(2))).Items);
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250), $"Recall took {watch.Elapsed}");
        }
    }

    [PostgreSqlFact]
    public async Task Operator_controls_preserve_provenance_and_remove_stale_recall_and_replays()
    {
        await using var companion = new CompanionApp();
        var provider = new ControlledEmbeddingProvider();
        await using var semantic = companion.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILocalEmbeddingProvider>(provider)));
        using var producer = AuthorizedClient(companion);
        using var pendingReader = RestrictedClient(semantic);
        await using var standalone = new StandaloneApp();
        await using var owner = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var browser = owner.CreateClient();
        var token = await GetOperatorTokenAsync(browser);

        var original = SyntheticDiscussion(companion.Project) with { Summary = "Papaya growing notes." };
        var current = original with { ExpectedRevision = 1, SubmissionId = "second", Summary = "Cucumber growing notes." };
        Assert.Equal(1, (await SubmitDiscussion(producer, original)).Revision);
        Assert.Equal(2, (await SubmitDiscussion(producer, current)).Revision);
        var exact = new { original.Project, original.ThreadId };
        using var caseChanged = await Post("inspect", exact with { Project = original.Project.ToUpperInvariant() });
        Assert.Equal(HttpStatusCode.NotFound, caseChanged.StatusCode);

        var correction = new
        {
            original.Project, original.ThreadId, expectedRevision = 2,
            submissionId = "operator-correction", summary = "Blackberry growing notes."
        };
        var unrelatedQuery = new RecallRequest(original.Project, "synthetic paraphrase", 1);
        provider.BeforeEncode = async () =>
        {
            using var corrected = await Post("correct", correction);
            corrected.EnsureSuccessStatusCode();
        };
        Assert.Empty((await RecallDiscussion(pendingReader, unrelatedQuery)).Items);
        Assert.Contains(current.Summary, Assert.Single(provider.Requests));
        provider.BeforeEncode = null;
        using var retry = await Post("correct", correction);
        Assert.Equal(3, (await retry.Content.ReadFromJsonAsync<RevisionReceipt>(Json))!.Revision);
        using var stale = await Post("correct", correction with { submissionId = "stale-correction" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var producerImpersonation = current with
        {
            ExpectedRevision = correction.expectedRevision, SubmissionId = correction.submissionId, Summary = correction.summary
        };
        using var producerRetry = await producer.PostAsJsonAsync(DiscussionRevisionsPath, producerImpersonation, Json);
        Assert.Equal(HttpStatusCode.Conflict, producerRetry.StatusCode);

        using var inspected = await Post("inspect", exact);
        Assert.True(inspected.Headers.CacheControl!.NoStore);
        var view = (await inspected.Content.ReadFromJsonAsync<OperatorInspection>(Json))!;
        Assert.False(view.IsRetired);
        Assert.Equal(new[] { original.Summary, current.Summary },
            view.HistoricalRevisions.OrderBy(item => item.Revision).Select(item => item.Summary).ToArray());
        Assert.Equal(3, view.CurrentRevision.Revision);
        Assert.Equal(original.SourceId, view.CurrentRevision.SourceId);
        Assert.Equal(original.Locator, view.CurrentRevision.Locator);
        Assert.Equal(original.SubmittedBy, view.CurrentRevision.SubmittedBy);
        Assert.True(view.CurrentRevision.CorrectedByOperator);
        Assert.Empty((await RecallDiscussion(producer, unrelatedQuery with { Query = "papaya" })).Items);
        Assert.Empty((await RecallDiscussion(producer, unrelatedQuery with { Query = "cucumber" })).Items);

        var correctedQuery = unrelatedQuery with { Query = "blackberry" };
        using var ownerRecall = await Post("recall", correctedQuery);
        var hit = Assert.Single((await ownerRecall.Content.ReadFromJsonAsync<RecallResult>(Json))!.Items);
        Assert.Equal(Assert.Single((await RecallDiscussion(producer, correctedQuery)).Items), hit);
        Assert.Contains("current discussion summary", hit.Reason);

        var retire = new { original.Project, original.ThreadId, expectedRevision = 3 };
        using var staleRetire = await Post("retire", retire with { expectedRevision = 2 });
        Assert.Equal(HttpStatusCode.Conflict, staleRetire.StatusCode);
        provider.BeforeEncode = async () =>
        {
            using var retired = await Post("retire", retire);
            Assert.Equal(HttpStatusCode.NoContent, retired.StatusCode);
        };
        Assert.Empty((await RecallDiscussion(pendingReader, unrelatedQuery)).Items);
        provider.BeforeEncode = null;

        using var retiredInspection = await Post("inspect", exact);
        var retiredView = (await retiredInspection.Content.ReadFromJsonAsync<OperatorInspection>(Json))!;
        Assert.True(retiredView.IsRetired);
        Assert.Equal(view.CurrentRevision, retiredView.CurrentRevision);
        Assert.Empty((await RecallDiscussion(producer, correctedQuery)).Items);
        var queuedSuccessor = current with { ExpectedRevision = 3, SubmissionId = "queued", Summary = "Queued synthetic revision." };
        using var retiredWrite = await producer.PostAsJsonAsync(DiscussionRevisionsPath, queuedSuccessor, Json);
        Assert.Equal(HttpStatusCode.Conflict, retiredWrite.StatusCode);

        var forget = new { original.Project, original.ThreadId, expectedRevision = 3, expectedRetired = true, confirmThreadId = original.ThreadId };
        using var staleForget = await Post("forget", forget with { expectedRevision = 2 });
        Assert.Equal(HttpStatusCode.Conflict, staleForget.StatusCode);
        using var staleState = await Post("forget", forget with { expectedRetired = false });
        Assert.Equal(HttpStatusCode.Conflict, staleState.StatusCode);
        using var forgotten = await Post("forget", forget);
        Assert.Equal(HttpStatusCode.NoContent, forgotten.StatusCode);
        using var missing = await Post("inspect", exact);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty((await RecallDiscussion(producer, correctedQuery)).Items);
        foreach (var replay in new[] { original, current, queuedSuccessor, original with { SubmissionId = "fresh" } })
        {
            using var blockedReplay = await producer.PostAsJsonAsync(DiscussionRevisionsPath, replay, Json);
            Assert.Equal(HttpStatusCode.Conflict, blockedReplay.StatusCode);
        }

        using var services = owner.Services.CreateScope();
        var repository = services.ServiceProvider.GetRequiredService<DiscussionRepository>();
        Assert.Empty(await repository.GetHistoryAsync(original.Project, original.ThreadId, default));

        Task<HttpResponseMessage> Post(string action, object payload) =>
            PostScopeChangeAsync(browser, DiscussionOperatorPath + action, payload, token);
    }

    [PostgreSqlFact]
    public async Task Forgetting_an_active_thread_discards_in_flight_semantic_recall()
    {
        await using var companion = new CompanionApp();
        var provider = new ControlledEmbeddingProvider();
        await using var semantic = companion.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILocalEmbeddingProvider>(provider)));
        using var producer = AuthorizedClient(companion);
        using var pendingReader = RestrictedClient(semantic);
        await using var standalone = new StandaloneApp();
        await using var owner = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var browser = owner.CreateClient();
        var token = await GetOperatorTokenAsync(browser);
        var revision = SyntheticDiscussion(companion.Project) with { Summary = "Synthetic avocados." };
        await SubmitDiscussion(producer, revision);
        provider.BeforeEncode = async () =>
        {
            using var forgotten = await PostScopeChangeAsync(browser, DiscussionOperatorPath + "forget",
                new { revision.Project, revision.ThreadId, expectedRevision = 1, expectedRetired = false, confirmThreadId = revision.ThreadId }, token);
            Assert.Equal(HttpStatusCode.NoContent, forgotten.StatusCode);
        };

        Assert.Empty((await RecallDiscussion(pendingReader, new RecallRequest(revision.Project, "paraphrase", 1))).Items);
        Assert.Contains(revision.Summary, Assert.Single(provider.Requests));
        provider.BeforeEncode = null;
        Assert.Empty((await RecallDiscussion(pendingReader, new RecallRequest(revision.Project, "avocados", 1))).Items);
        Assert.Single(provider.Requests);
    }

    private sealed record OperatorInspection(
        bool IsRetired, OperatorRevision CurrentRevision, OperatorRevision[] HistoricalRevisions);

    private sealed record OperatorRevision(
        int Revision, string Summary, string SourceId, string Locator, string SubmittedBy, bool CorrectedByOperator);
}
