using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class AcceptedWorkRequestTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    [AcceptedPostgreSqlFact]
    public async Task Hosted_worker_runs_maintenance_and_resumes_source_review_after_api_restart()
    {
        await using var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE"));
        await admin.OpenAsync();
        var database = "mwb_worker_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            await create.ExecuteNonQueryAsync();

        var connectionString = new NpgsqlConnectionStringBuilder(admin.ConnectionString)
        {
            Database = database,
            Password = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")).Password
        }.ConnectionString;
        try
        {
            const string project = "synthetic-http-recovery";
            var submission = new AgentMemorySubmission
            {
                SubmissionId = "http-receipt",
                Project = project,
                SubmittedBy = "synthetic-agent",
                Kind = AgentMemoryKind.Observation,
                Text = "Synthetic HTTP receipt rationale.",
                Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "fixture", Locator = "record/1" }
            };
            string archive;
            string candidate;
            await using (var app = OpenApp(connectionString))
            {
                using var client = app.CreateClient();
                await WaitUntilAsync(async () => (await ReadAsync(client, "/health")).GetProperty("backgroundWorker").GetString() == "Healthy");

                using var response = await client.PostAsJsonAsync("/api/memory/submissions", submission, Json);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                var outcome = (await response.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!;
                Assert.True(outcome.MaintenanceQueued);
                using var custom = await client.PostAsJsonAsync($"/api/memory/{outcome.Memory.Id}/maintenance", new { attemptId = "custom-http", maxItems = 7 }, Json);
                Assert.Equal(HttpStatusCode.Accepted, custom.StatusCode);
                using var conflict = await client.PostAsJsonAsync($"/api/memory/{outcome.Memory.Id}/maintenance", new { attemptId = "custom-http", maxItems = 8 }, Json);
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                await WaitUntilAsync(async () => (await ReadAsync(client, $"/api/memory-maintenance/runs?project={project}")).GetArrayLength() == 4);

                var token = (await ReadAsync(client, "/api/antiforgery")).GetProperty("token").GetString();
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent("""
                    {"format":"memory-workbench-synthetic-session-v1","synthetic":true,"source_id":"http-recovery","project":"synthetic-http-recovery","records":[{"id":"r1","sequence":1,"actor":"agent","kind":"claim","text":"Synthetic source claim."}]}
                    """, Encoding.UTF8, "application/json"), "source", "synthetic.json");
                using var import = new HttpRequestMessage(HttpMethod.Post, "/api/imports") { Content = form };
                import.Headers.Add("RequestVerificationToken", token);
                using var imported = await client.SendAsync(import);
                Assert.Equal(HttpStatusCode.Accepted, imported.StatusCode);
                archive = (await imported.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("archiveId").GetString()!;
                await WaitUntilAsync(async () => (await ReadAsync(client, $"/api/sources/{archive}/status")).GetProperty("status").GetString() == "AwaitingReview");
                candidate = (await ReadAsync(client, $"/api/sources/{archive}/candidates"))[0].GetProperty("id").GetString()!;
            }

            await using var restarted = OpenApp(connectionString);
            using var fresh = restarted.CreateClient();
            var decision = new { candidateId = candidate, decision = "Accepted", reviewer = "synthetic-http-reviewer" };
            using var review = await fresh.PostAsJsonAsync("/api/candidates/review", decision, Json);
            Assert.Equal(HttpStatusCode.Accepted, review.StatusCode);
            using var competing = await fresh.PostAsJsonAsync("/api/candidates/review", decision with { decision = "Rejected" }, Json);
            Assert.Equal(HttpStatusCode.Conflict, competing.StatusCode);
            await WaitUntilAsync(async () => (await ReadAsync(fresh, $"/api/sources/{archive}/status")).GetProperty("status").GetString() == "Reviewed");
            var finding = (await ReadAsync(fresh, $"/api/sources/{archive}/findings"))[0];
            Assert.Equal("synthetic-http-reviewer", finding.GetProperty("reviewedBy").GetString());
            using var replay = await fresh.PostAsJsonAsync("/api/candidates/review", decision, Json);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static WebApplicationFactory<Program> OpenApp(string connectionString) =>
        new AcceptedApp(connectionString);

    private static async Task<JsonElement> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!await condition())
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
    }

    private sealed class AcceptedApp(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:workbench", connectionString);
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
