using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string EvaluationPythonVariable = "MEMORY_WORKBENCH_TEST_EMBEDDING_PYTHON";
    private const string EvaluationModelVariable = "MEMORY_WORKBENCH_TEST_EMBEDDING_MODEL";

    private sealed record SemanticDocument(string Id, string Project, string Text, bool Historical);
    private sealed record SemanticCase(string Id, string Category, string Project, string Query, string? Gold);
    private sealed record SemanticFixture(SemanticDocument[] Documents, SemanticCase[] Cases);
    private sealed record SemanticObservation(SemanticCase Case, string? Citation, double Milliseconds);

    [LocalEmbeddingFact]
    public async Task Evaluate_semantic_discussion_recall_holdout()
    {
        string[] fixtures =
        [
            "semantic-retrieval-holdout-v1.json",
            "semantic-retrieval-holdout-v2.json",
            "semantic-retrieval-holdout-v3.json"
        ];
        var recoveredParaphrases = 0;
        List<string> failures = [];
        foreach (var fixtureFile in fixtures)
        {
            var (lexical, semantic, unavailable) = await EvaluateSemanticFixture(fixtureFile);
            if (unavailable > 0)
                failures.Add($"{fixtureFile}: model unavailable on {unavailable} timed calls.");

            recoveredParaphrases += semantic.Zip(lexical).Count(pair =>
                pair.First.Case.Category == "paraphrase" && pair.First.Citation == pair.First.Case.Gold &&
                pair.Second.Citation != pair.Second.Case.Gold);

            foreach (var item in semantic)
            {
                if (item.Citation != item.Case.Gold &&
                    (item.Citation is not null || item.Case.Category is "direct" or "scope" or "revision"))
                {
                    failures.Add($"{fixtureFile}/{item.Case.Id}: expected {item.Case.Gold ?? "abstain"}, " +
                        $"got {item.Citation ?? "abstain"}");
                }
            }
        }

        output.WriteLine($"Additional paraphrases across all fixtures: {recoveredParaphrases}");
        if (recoveredParaphrases == 0)
            failures.Add("No additional paraphrase recovered across the three frozen fixtures.");

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [LocalEmbeddingFact]
    public Task Evaluate_semantic_discussion_recall_blind_holdout() =>
        RequireIndependentGain("semantic-retrieval-holdout-v4.json");

    [LocalEmbeddingFact]
    public Task Evaluate_semantic_discussion_recall_blind_holdout_v5() =>
        RequireIndependentGain("semantic-retrieval-holdout-v5.json");

    [LocalEmbeddingFact]
    public Task Evaluate_semantic_discussion_recall_blind_holdout_v6() =>
        RequireIndependentGain("semantic-retrieval-holdout-v6.json");

    private async Task RequireIndependentGain(string fixture)
    {
        var (lexical, semantic, unavailable) = await EvaluateSemanticFixture(fixture);
        Assert.Equal(0, unavailable);
        Assert.All(semantic.Where(item => item.Citation is not null || item.Case.Category is "direct" or "scope" or "revision"),
            item => Assert.Equal(item.Case.Gold, item.Citation));
        Assert.Contains(semantic.Zip(lexical), pair => pair.First.Case.Category == "paraphrase"
            && pair.First.Citation == pair.First.Case.Gold && pair.Second.Citation != pair.First.Case.Gold);
    }

    private async Task<(List<SemanticObservation> Lexical, List<SemanticObservation> Semantic, int Unavailable)>
        EvaluateSemanticFixture(string fixtureFile)
    {
        var fixture = JsonSerializer.Deserialize<SemanticFixture>(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixtureFile)), Json)!;
        Assert.Equal(fixture.Cases.Length, fixture.Cases.DistinctBy(item => item.Id).Count());
        Assert.All(fixture.Cases.Where(item => item.Gold is not null), item =>
            Assert.Single(fixture.Documents, doc => doc.Id == item.Gold && doc.Project == item.Project && !doc.Historical));
        output.WriteLine($"Holdout fixture {fixtureFile}");
        var schema = "semantic_holdout_" + Guid.NewGuid().ToString("N");
        List<SemanticObservation> lexical = [], semantic = [];
        var unavailable = 0;
        try
        {
            await SeedSemanticFixture(fixture, schema);
            foreach (var group in fixture.Cases.GroupBy(item => item.Project))
            {
                var project = group.Key;
                await using var baselineApp = new CompanionApp(project: project, databaseSchema: schema,
                    configureSettings: settings =>
                    {
                        settings["DiscussionRecall:Embedding:PythonExecutable"] = "";
                        settings["DiscussionRecall:Embedding:ModelDirectory"] = "";
                    });
                await using var modelHost = new CompanionApp(project: project, databaseSchema: schema,
                    configureSettings: settings =>
                    {
                        settings["DiscussionRecall:Embedding:PythonExecutable"] = Environment.GetEnvironmentVariable(EvaluationPythonVariable);
                        settings["DiscussionRecall:Embedding:ModelDirectory"] = Environment.GetEnvironmentVariable(EvaluationModelVariable);
                    });
                await using var modelApp = modelHost.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                {
                    var registration = Assert.Single(services, service => service.ServiceType == typeof(ILocalEmbeddingProvider));
                    services.AddSingleton(sp => (LocalEmbeddingProvider)registration.ImplementationFactory!(sp));
                    services.AddSingleton<ILocalEmbeddingProvider>(sp => new CountingEmbeddingProvider(sp.GetRequiredService<LocalEmbeddingProvider>()));
                }));
                using var baselineClient = AuthorizedClient(baselineApp);
                using var modelClient = RestrictedClient(modelApp);
                Assert.Null(baselineApp.Services.GetService<ILocalEmbeddingProvider>());
                var provider = Assert.IsType<CountingEmbeddingProvider>(modelApp.Services.GetRequiredService<ILocalEmbeddingProvider>());
                using var process = Process.GetCurrentProcess();

                using var warmupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var coldTimer = Stopwatch.StartNew();
                Assert.Null(await provider.EncodeAsync(["synthetic cold start"], warmupTimeout.Token));
                output.WriteLine($"Cold provider returned lexical control in {coldTimer.Elapsed.TotalMilliseconds:F2}ms");
                Assert.True(coldTimer.Elapsed < TimeSpan.FromMilliseconds(250));
                float[][]? warmup;
                do
                {
                    warmup = await provider.EncodeAsync(["synthetic warmup", "local inference startup"], warmupTimeout.Token);
                    if (warmup is null) await Task.Delay(20, warmupTimeout.Token);
                } while (warmup is null);
                Assert.NotNull(warmup);
                Assert.Equal(2, warmup.Length);
                output.WriteLine($"Cold through first usable batch {coldTimer.Elapsed.TotalMilliseconds:F2}ms");
                var warmupRequest = new RecallRequest(project, "unrelated warmup phrase", 1);
                await RecallDiscussion(baselineClient, warmupRequest);
                await RecallDiscussion(modelClient, warmupRequest);

                process.Refresh();
                var startingCpu = process.TotalProcessorTime;
                var startingCalls = provider.Calls;
                var startingUnavailable = provider.Unavailable;
                foreach (var item in group)
                {
                    var request = new RecallRequest(project, item.Query, 1);
                    var watch = Stopwatch.StartNew();
                    var baseline = (await RecallDiscussion(baselineClient, request)).Items.SingleOrDefault()?.ThreadId;
                    lexical.Add(new(item, baseline, watch.Elapsed.TotalMilliseconds));
                    watch.Restart();
                    var hit = (await RecallDiscussion(modelClient, request)).Items.SingleOrDefault();
                    semantic.Add(new(item, hit?.ThreadId, watch.Elapsed.TotalMilliseconds));
                    if (hit is not null)
                    {
                        var document = Assert.Single(fixture.Documents, doc => doc.Project == project && doc.Id == hit.ThreadId);
                        Assert.Equal(document.Text, hit.Summary);
                        Assert.Equal("source-a", hit.SourceId);
                        Assert.Equal(document.Id, hit.Locator);
                        Assert.Equal(document.Id == "revised" ? 2 : 1, hit.Revision);
                    }

                    output.WriteLine($"{item.Id} ({item.Category}) gold={item.Gold ?? "abstain"} " +
                        $"lexical={baseline ?? "abstain"} {lexical[^1].Milliseconds:F4}ms " +
                        $"semantic={hit?.ThreadId ?? "abstain"} {semantic[^1].Milliseconds:F4}ms reason={hit?.Reason}");
                }

                process.Refresh();
                var projectUnavailable = provider.Unavailable - startingUnavailable;
                unavailable += projectUnavailable;
                output.WriteLine($"{project} test host CPU increase (both arms, excludes provider subprocess) " +
                    $"{(process.TotalProcessorTime - startingCpu).TotalMilliseconds:F1}ms " +
                    $"test host peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB " +
                    $"timed provider calls {provider.Calls - startingCalls} " +
                    $"unavailable {projectUnavailable}");
            }
        }
        finally
        {
            await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE"));
            await connection.OpenAsync();
            using var identifiers = new NpgsqlCommandBuilder();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {identifiers.QuoteIdentifier(schema)} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }

        ReportSemantic("lexical", lexical);
        ReportSemantic("semantic", semantic);
        Assert.All(semantic, item => Assert.True(item.Milliseconds <= 250,
            $"{item.Case.Id} exceeded the 250 ms deadline ({item.Milliseconds:F1} ms)."));
        return (lexical, semantic, unavailable);
    }

    [LocalEmbeddingFact]
    public async Task Cold_semantic_recall_returns_current_lexical_citation_before_model_startup()
    {
        await using var baseline = new CompanionApp();
        using var writer = AuthorizedClient(baseline);
        var submission = SyntheticDiscussion(baseline.Project) with { Summary = "Courier receipts use the copper ledger." };
        await SubmitDiscussion(writer, submission);
        await using var host = new CompanionApp(project: baseline.Project, configureSettings: settings =>
        {
            settings["DiscussionRecall:Embedding:PythonExecutable"] = Environment.GetEnvironmentVariable(EvaluationPythonVariable);
            settings["DiscussionRecall:Embedding:ModelDirectory"] = Environment.GetEnvironmentVariable(EvaluationModelVariable);
        });
        using var client = RestrictedClient(host);
        var request = new RecallRequest(baseline.Project, "copper ledger", 2);
        var expected = (await RecallDiscussion(writer, request)).Items;
        Assert.Single(expected);
        var watch = Stopwatch.StartNew();
        var actual = (await RecallDiscussion(client, request)).Items;
        watch.Stop();
        output.WriteLine($"First restricted recall with a cold worker: {watch.Elapsed.TotalMilliseconds:F2}ms");
        Assert.Equal(expected, actual);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250));
    }

    [LocalEmbeddingFact]
    public async Task Maximum_real_embedding_batch_observes_deadline_cancellation_and_recovery()
    {
        using var provider = new LocalEmbeddingProvider(Environment.GetEnvironmentVariable(EvaluationPythonVariable)!,
            Environment.GetEnvironmentVariable(EvaluationModelVariable)!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task AwaitReady()
        {
            while (await provider.EncodeAsync(["Local readiness probe."], deadline.Token) is null)
                await Task.Delay(20, deadline.Token);
        }

        await AwaitReady();
        var passage = string.Concat(Enumerable.Repeat("paper ", 180));
        var batch = Enumerable.Repeat(passage, 33).ToArray();
        var watch = Stopwatch.StartNew();
        var result = await provider.EncodeAsync(batch, deadline.Token);
        watch.Stop();
        output.WriteLine($"33 long texts returned {(result is null ? "lexical control" : "vectors")} in {watch.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250));
        if (result is not null) Assert.Equal(33, result.Length);
        await AwaitReady();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        watch.Restart();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.EncodeAsync(batch, cancel.Token));
        watch.Stop();
        output.WriteLine($"Real caller cancellation returned in {watch.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250));
        await AwaitReady();
    }

    [Fact]
    public async Task Missing_local_embedding_artifacts_report_unavailability_and_preserve_cancellation()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var provider = new LocalEmbeddingProvider(Path.Combine(missing, "python"), missing);
        Assert.Null(await provider.EncodeAsync(["synthetic input"], CancellationToken.None));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.EncodeAsync(["synthetic input"], cancellation.Token));
    }

    [PostgreSqlFact]
    public async Task Semantic_recall_only_embeds_current_authorized_summaries_and_falls_back_when_unavailable()
    {
        await using var app = new CompanionApp(configureSettings: settings =>
            AddDiscussionGrant(settings, settings["CompanionAccess:Grants:0:Project"]!, "synthetic-caller", "private-source"));
        var provider = new ControlledEmbeddingProvider();
        await using var modelApp = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILocalEmbeddingProvider>(provider)));
        using var baselineClient = AuthorizedClient(app);
        using var modelClient = RestrictedClient(modelApp);
        using var privateClient = AuthorizedClient(app);
        privateClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OtherDiscussionToken);
        var original = SyntheticDiscussion(app.Project) with { Summary = "Early rejected version." };
        await SubmitDiscussion(baselineClient, original);
        var current = original with { ExpectedRevision = 1, SubmissionId = "revision", Summary = "Rehearsal bookings use the navy ledger." };
        await SubmitDiscussion(baselineClient, current);
        var hidden = current with { ExpectedRevision = 0, ThreadId = "private-thread", SubmissionId = "private-submit",
            SourceId = "private-source", Summary = "Same-project private synthetic figures." };
        await SubmitDiscussion(privateClient, hidden);
        await using var foreignApp = new CompanionApp(project: app.Project.ToUpperInvariant());
        using var foreignClient = AuthorizedClient(foreignApp);
        await SubmitDiscussion(foreignClient, hidden with
        {
            Project = foreignApp.Project, SourceId = "source-a", Summary = "Other-project synthetic figures."
        });

        var semanticRequest = new RecallRequest(app.Project, "practice reservation", 2);
        Assert.Empty((await RecallDiscussion(baselineClient, semanticRequest)).Items);
        var match = Assert.Single((await RecallDiscussion(modelClient, semanticRequest)).Items);
        Assert.Equal(current.ThreadId, match.ThreadId);
        Assert.Equal(2, match.Revision);
        Assert.Equal(new[] { semanticRequest.Query, current.Summary }, Assert.Single(provider.Requests));

        using var denied = await modelClient.PostAsJsonAsync(DiscussionRecallPath,
            semanticRequest with { Project = foreignApp.Project }, Json);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Single(provider.Requests);

        var fallbackRequest = semanticRequest with { Query = "navy ledger" };
        var expected = (await RecallDiscussion(baselineClient, fallbackRequest)).Items;
        Assert.Single(expected);
        provider.Encode = _ => null;
        Assert.Equal(expected, (await RecallDiscussion(modelClient, fallbackRequest)).Items);
        Assert.Equal(new[] { fallbackRequest.Query, current.Summary }, provider.Requests[^1]);

        provider.Encode = texts => texts.Select(_ => new[] { float.NaN, 0f }).ToArray();
        Assert.Equal(expected, (await RecallDiscussion(modelClient, fallbackRequest)).Items);
        Assert.Equal(3, provider.Requests.Count);

        var successor = current with { ExpectedRevision = 2, SubmissionId = "successor",
            Summary = "Rehearsal bookings use the navy ledger, replacing the slate tablet." };
        provider.BeforeEncode = async () => Assert.Equal(3, (await SubmitDiscussion(baselineClient, successor)).Revision);
        provider.Encode = texts => texts.Select(_ => new[] { 1f, 0f }).ToArray();
        Assert.Empty((await RecallDiscussion(modelClient, semanticRequest)).Items);
        Assert.Equal(new[] { semanticRequest.Query, current.Summary }, provider.Requests[^1]);
        provider.BeforeEncode = null;
        Assert.Equal(3, Assert.Single((await RecallDiscussion(modelClient, fallbackRequest)).Items).Revision);

        Assert.Equal(provider.Snapshots[0], provider.Snapshots[1]);
        Assert.NotEqual(provider.Snapshots[0], provider.Snapshots[^1]);

        var zero = original with { ThreadId = "zero-vector", SubmissionId = "zero-submit",
            Summary = "An eligible unrelated summary with a zero embedding." };
        await SubmitDiscussion(baselineClient, zero);
        provider.Encode = texts => texts
            .Select(text => text == zero.Summary ? new[] { 0f, 0f } : new[] { 1f, 0f }).ToArray();
        var nonzeroMatch = Assert.Single((await RecallDiscussion(modelClient, semanticRequest)).Items);
        Assert.Equal(successor.ThreadId, nonzeroMatch.ThreadId);
        Assert.Equal(3, nonzeroMatch.Revision);
        Assert.Contains(zero.Summary, provider.Requests[^1]);

        provider.Encode = texts => texts.Select((text, index) => index == 0 ? new[] { 1f, 0f }
            : text == zero.Summary ? new[] { 0f, 0f } : new[] { .6f, .8f }).ToArray();
        provider.Verify = (query, summary) =>
        {
            Assert.Equal(semanticRequest.Query, query);
            Assert.Equal(successor.Summary, summary);
            return Task.FromResult<float?>(4f);
        };
        Assert.Equal(3, Assert.Single((await RecallDiscussion(modelClient, semanticRequest)).Items).Revision);
        provider.Verify = async (_, summary) =>
        {
            Assert.Equal(successor.Summary, summary);
            var correction = successor with { ExpectedRevision = 3, SubmissionId = "verifier-correction",
                Summary = "Rehearsal bookings use the navy ledger, confirmed by the coordinator." };
            Assert.Equal(4, (await SubmitDiscussion(baselineClient, correction)).Revision);
            return 4f;
        };
        Assert.Empty((await RecallDiscussion(modelClient, semanticRequest)).Items);

        for (var index = 0; index < 31; index++)
        {
            await SubmitDiscussion(baselineClient, original with { ThreadId = $"overflow-{index}",
                SubmissionId = $"overflow-submit-{index}", Summary = "Other synthetic material." });
        }

        var callsBeforeOverflow = provider.Requests.Count;
        var lexicalOverflow = (await RecallDiscussion(baselineClient, fallbackRequest)).Items;
        Assert.Single(lexicalOverflow);
        Assert.Equal(lexicalOverflow, (await RecallDiscussion(modelClient, fallbackRequest)).Items);
        Assert.Equal(callsBeforeOverflow, provider.Requests.Count);
    }

    private static async Task SeedSemanticFixture(SemanticFixture fixture, string schema)
    {
        foreach (var project in fixture.Documents.GroupBy(doc => doc.Project))
        {
            await using var app = new CompanionApp(project: project.Key, databaseSchema: schema);
            using var client = AuthorizedClient(app);
            foreach (var doc in project.OrderByDescending(doc => doc.Historical))
            {
                var previous = doc.Id == "revised" ? 1 : 0;
                var threadId = doc.Historical ? "revised" : doc.Id;
                var request = new RevisionRequest(doc.Project, threadId, previous, doc.Id, doc.Text,
                    "source-a", doc.Id, "synthetic-caller");
                Assert.Equal(previous + 1, (await SubmitDiscussion(client, request)).Revision);
            }
        }
    }

    private static HttpClient RestrictedClient(WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private void ReportSemantic(string arm, List<SemanticObservation> observations)
    {
        foreach (var group in observations.GroupBy(item => item.Case.Category))
            output.WriteLine($"{arm} {group.Key} correct={group.Count(item => item.Citation == item.Case.Gold)}/{group.Count()}");

        var gold = observations.Count(item => item.Case.Gold is not null);
        var found = observations.Count(item => item.Citation is not null && item.Citation == item.Case.Gold);
        var emitted = observations.Count(item => item.Citation is not null);
        var falseCitations = observations.Count(item => item.Case.Gold is null && item.Citation is not null);
        var times = observations.Select(item => item.Milliseconds).Order().ToArray();
        double Percentile(double p) => times[(int)Math.Ceiling(p * times.Length) - 1];
        output.WriteLine($"{arm} top1Recall={found}/{gold} citationPrecision={found}/{emitted} " +
            $"falseCitations={falseCitations}/{observations.Count - gold} p50={Percentile(.50):F4}ms p95={Percentile(.95):F4}ms");
    }

    private sealed class CountingEmbeddingProvider(ILocalEmbeddingProvider inner) : ILocalEmbeddingProvider
    {
        public int Calls { get; private set; }
        public int Unavailable { get; private set; }

        public Task<float?> AnswerabilityAsync(string query, string summary, CancellationToken cancellationToken) =>
            CountAsync(() => inner.AnswerabilityAsync(query, summary, cancellationToken));

        public Task<float[][]?> EncodeAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken, string? snapshotKey = null) =>
            CountAsync(() => inner.EncodeAsync(texts, cancellationToken, snapshotKey));

        private async Task<T> CountAsync<T>(Func<Task<T>> operation)
        {
            Calls++;
            try
            {
                var result = await operation();
                if (result is null) Unavailable++;
                return result;
            }
            catch (OperationCanceledException)
            {
                Unavailable++;
                throw;
            }
        }
    }

    private sealed class ControlledEmbeddingProvider : ILocalEmbeddingProvider
    {
        public List<string[]> Requests { get; } = [];
        public List<string?> Snapshots { get; } = [];
        public Func<IReadOnlyList<string>, float[][]?> Encode { get; set; } =
            texts => texts.Select(_ => new[] { 1f, 0f }).ToArray();

        public Func<Task>? BeforeEncode { get; set; }

        public Func<string, string, Task<float?>> Verify { get; set; } = (_, _) => Task.FromResult<float?>(null);

        public Task<float?> AnswerabilityAsync(string query, string summary, CancellationToken cancellationToken) =>
            Verify(query, summary);

        public async Task<float[][]?> EncodeAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken, string? snapshotKey = null)
        {
            Snapshots.Add(snapshotKey);
            Requests.Add(texts.ToArray());
            if (BeforeEncode is not null)
                await BeforeEncode();

            return Encode(texts);
        }
    }

    private sealed class LocalEmbeddingFactAttribute : FactAttribute
    {
        public LocalEmbeddingFactAttribute()
        {
            if (new[] { "MEMORY_WORKBENCH_TEST_DATABASE", EvaluationPythonVariable, EvaluationModelVariable }
                .Any(variable => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable))))
            {
                Skip = "Requires a disposable PostgreSQL database and explicitly selected local Python and model paths.";
            }
        }
    }
}
