using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using MemoryWorkbench.Core;
using Xunit;
using Xunit.Abstractions;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests(ITestOutputHelper output)
{
    private sealed record EvalDocument(string Id, string Project, string Text, string SourceType, string SourceId,
        string Locator, MemoryLifecycle Lifecycle, MemoryVerification Verification, string[] Tags);
    private sealed record EvalCase(string Id, string Category, string Project, string Query, string[] Tags,
        string[] Relevant, string[] Forbidden);
    private sealed record EvalFixture(EvalDocument[] Documents, EvalCase[] Cases);
    private sealed record EvalObservation(EvalCase Case, string? Citation, double Milliseconds);

    [PostgreSqlFact]
    public async Task Evaluate_retrieval_v1()
    {
        var fixture = JsonSerializer.Deserialize<EvalFixture>(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "retrieval-eval-v1.json")), Json)!;
        Assert.InRange(fixture.Cases.Length, 25, 30);
        Assert.Equal(new[] { "answerable", "contradicted", "out-of-scope", "stale", "unsupported" },
            fixture.Cases.Select(c => c.Category).Distinct().Order());
        Assert.Equal(fixture.Cases.Length, fixture.Cases.DistinctBy(c => c.Id).Count());
        var documents = fixture.Documents.ToDictionary(d => d.Id);
        var prefix = $"retrieval-v1-{Guid.NewGuid():N}/";
        var records = fixture.Documents.Select(doc => QueryMemory(prefix + doc.Project, doc.Id, doc.Text) with
        {
            Evidence = new MemoryEvidence { SourceType = doc.SourceType, SourceId = doc.SourceId, Locator = doc.Locator },
            Lifecycle = doc.Lifecycle, Verification = doc.Verification, Tags = doc.Tags
        }).ToArray();
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        await Store(app.Services, [], records);
        // Warm both paths before timing. Timings include selection of a citation.
        await http.GetFromJsonAsync<ProjectKnowledgeContext>(ContextPath(prefix + fixture.Cases[0].Project), Json);
        _ = StaticCitation(fixture.Documents, fixture.Cases[0]);

        List<EvalObservation> filtered = [], baseline = [];
        foreach (var item in fixture.Cases)
        {
            Assert.Empty(item.Relevant.Intersect(item.Forbidden));
            Assert.All(item.Relevant.Concat(item.Forbidden), id => Assert.True(documents.ContainsKey(id), id));
            Assert.All(item.Relevant, id => Assert.Equal(item.Project, documents[id].Project));
            var watch = Stopwatch.StartNew();
            var plain = StaticCitation(fixture.Documents, item);
            baseline.Add(new(item, plain, watch.Elapsed.TotalMilliseconds));

            watch.Restart();
            var path = ContextPath(prefix + item.Project, item.Query, tags: item.Tags.Length == 0 ? null : string.Join(',', item.Tags));
            var context = await http.GetFromJsonAsync<ProjectKnowledgeContext>(path, Json);
            var citation = context!.Memories.FirstOrDefault(m => m.Verification == MemoryVerification.Supported);
            var elapsed = watch.Elapsed.TotalMilliseconds;
            if (citation is not null)
            {
                var document = documents[citation.SubmissionId];
                Assert.Equal(prefix + item.Project, citation.Project);
                Assert.Equal(new MemoryEvidence { SourceType = document.SourceType, SourceId = document.SourceId,
                    Locator = document.Locator }, citation.Evidence);
            }
            filtered.Add(new(item, citation?.SubmissionId, elapsed));
            bool Correct(string? id) => id is null ? item.Relevant.Length == 0 : item.Relevant.Contains(id);
            output.WriteLine($"{item.Id} ({item.Category}) expected={string.Join(',', item.Relevant)} " +
                $"MWB={citation?.SubmissionId ?? "abstain"} correct={Correct(citation?.SubmissionId)} {elapsed:F4}ms " +
                $"baseline={plain ?? "abstain"} correct={Correct(plain)} {baseline[^1].Milliseconds:F4}ms");
        }
        Report("MWB", filtered);
        Report("static", baseline);
    }

    private static string? StaticCitation(EvalDocument[] documents, EvalCase item)
    {
        var words = item.Query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return documents.Where(doc => doc.Project == item.Project)
            .Select(doc => new { doc.Id, Score = words.Count(word => doc.Text.Contains(word, StringComparison.OrdinalIgnoreCase)) })
            .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score).Select(hit => hit.Id).FirstOrDefault();
    }

    private void Report(string arm, List<EvalObservation> observations)
    {
        foreach (var category in observations.GroupBy(o => o.Case.Category))
        {
            var successes = category.Count(o => o.Citation is null ? o.Case.Relevant.Length == 0 : o.Case.Relevant.Contains(o.Citation));
            output.WriteLine($"{arm} {category.Key} correct={successes}/{category.Count()}");
        }
        var emitted = observations.Count(o => o.Citation is not null);
        var correct = observations.Count(o => o.Citation is not null && o.Case.Relevant.Contains(o.Citation));
        var gold = observations.Sum(o => o.Case.Relevant.Length);
        var missed = observations.Count(o => o.Citation is null && o.Case.Relevant.Length > 0);
        var elapsed = observations.Select(o => o.Milliseconds).Order().ToArray();
        double Percentile(double p) => elapsed[(int)Math.Ceiling(p * elapsed.Length) - 1];
        output.WriteLine($"{arm} coverage={correct}/{gold} citationCorrectness={correct}/{emitted} " +
            $"unsupportedClaims={emitted - correct}/{elapsed.Length} corrections={emitted - correct + missed}/{elapsed.Length} " +
            $"p50={Percentile(.50):F4}ms p95={Percentile(.95):F4}ms");
    }
}
