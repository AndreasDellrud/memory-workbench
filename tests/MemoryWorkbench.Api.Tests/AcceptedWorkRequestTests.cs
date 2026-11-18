using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapr.Client;
using Marten;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class AcceptedWorkRequestTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    [AcceptedPostgreSqlFact]
    public async Task HTTP_acceptance_captures_exact_requests_before_dispatch_and_conflicting_retry_is_409()
    {
        await using var app = new AcceptedApp();
        using var client = app.CreateClient();
        var project = "synthetic-http-recovery-" + Guid.NewGuid().ToString("N");
        var submission = new AgentMemorySubmission
        {
            SubmissionId = "http-receipt",
            Project = project,
            SubmittedBy = "synthetic-agent",
            Kind = AgentMemoryKind.Observation,
            Text = "Synthetic HTTP receipt rationale.",
            Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "fixture", Locator = "record/1" }
        };
        using var response = await client.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var outcome = (await response.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!;
        using var scope = app.Services.CreateScope();
        var requests = scope.ServiceProvider.GetRequiredService<AcceptedWorkRepository>();
        var initial = Assert.Single((await requests.ReadBatchAsync(project, 100, 0, null, default)).Maintenance);
        Assert.Equal(outcome.Memory.Id, initial.MemoryId);
        Assert.Equal("submission", initial.AttemptId);
        Assert.Equal(100, initial.MaxItems);
        using var custom = await client.PostAsJsonAsync($"/api/memory/{outcome.Memory.Id}/maintenance", new { project, attemptId = "custom-http", maxItems = 7 }, Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, custom.StatusCode);
        using var conflict = await client.PostAsJsonAsync($"/api/memory/{outcome.Memory.Id}/maintenance", new { project, attemptId = "custom-http", maxItems = 8 }, Json);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var receipts = await requests.ReadBatchAsync(project, 100, 0, null, default);
        Assert.Equal(7, Assert.Single(receipts.Maintenance, request => request.AttemptId == "custom-http").MaxItems);

        var source = scope.ServiceProvider.GetRequiredService<WorkbenchRepository>();
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            format = "memory-workbench-synthetic-session-v1",
            synthetic = true,
            source_id = "http-recovery",
            project,
            records = new[] { new { id = "r1", sequence = 1, actor = "agent", kind = "claim", text = "Synthetic source claim." } }
        }));
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        await source.ArchiveAsync(new SourceArchive { Id = hash, Sha256 = hash, OriginalBytes = bytes, FileName = "synthetic.json", ContentType = "application/json", ArchivedAtUtc = DateTimeOffset.UtcNow }, default);
        var parsed = new SessionFixtureParser().Parse(bytes);
        var candidates = new FixtureCandidateExtractor().Extract(parsed, hash);
        await source.StoreCandidatesAsync(hash, parsed, candidates, default);
        using var review = await client.PostAsJsonAsync("/api/candidates/review", new { candidateId = candidates[0].Id, decision = "Accepted", reviewer = "synthetic-http-reviewer" }, Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, review.StatusCode);
        using var competing = await client.PostAsJsonAsync("/api/candidates/review", new { candidateId = candidates[0].Id, decision = "Rejected", reviewer = "synthetic-http-reviewer" }, Json);
        Assert.Equal(HttpStatusCode.Conflict, competing.StatusCode);
        var receipt = Assert.Single((await requests.ReadBatchAsync(project, 100, 0, null, default)).Reviews);
        Assert.Equal(ReviewDecision.Accepted, receipt.Decision);
        Assert.Equal("synthetic-http-reviewer", receipt.Reviewer);
        Assert.Equal(ReviewDecision.Pending, (await source.GetCandidateAsync(candidates[0].Id, default))!.ReviewDecision);
        Assert.Equal(AcceptedWorkState.Pending, receipt.State);
    }

    private sealed class AcceptedApp : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:workbench", Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DaprClient>();
                services.AddSingleton(new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build());
            });
        }
    }
    private sealed class AcceptedPostgreSqlFactAttribute : FactAttribute
    {
        public AcceptedPostgreSqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")))
                Skip = "Requires an explicitly selected disposable PostgreSQL database.";
        }
    }
}
