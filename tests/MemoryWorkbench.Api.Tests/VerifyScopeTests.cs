using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string VerifyRoute = "/api/memory/verify";

    [Theory]
    [InlineData("http://localhost", "192.0.2.10")]
    [InlineData("http://rebound.example", "127.0.0.1")]
    public async Task Verify_scope_requires_an_allowed_host_and_loopback_client(string baseAddress, string remoteAddress)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Parse(remoteAddress));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress) });
        var token = await GetOperatorTokenAsync(client);
        using var response = await PostScopeChangeAsync(client, VerifyRoute, new { scope = "Project" }, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Verify_scope_is_forbidden_in_restricted_companion_mode()
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        using var response = await client.PostAsJsonAsync(VerifyRoute, new { scope = app.Project });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Verify_scope_survives_restart_and_audits_bounded_git_verdicts()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            const string scope = "Verify/Project";
            using var fixture = new RepositoryVerifierTests.RepositoryFixture();
            const string content = "A committed claim.\n";
            fixture.Write("claim.txt", content);
            const string removedContent = "This file will be removed.\n";
            fixture.Write("removed.txt", removedContent);
            var citedCommit = fixture.Commit();
            File.Delete(Path.Combine(fixture.Root, "removed.txt"));
            var head = fixture.Commit();
            fixture.Write("claim.txt", "Uncommitted content.\n");

            var digest = TrustedVerificationIdentity.ClaimContentSha256(content);
            AgentMemoryRecord Claim(string id, int position, string hash, string path = "claim.txt#L1") =>
                Observation(scope, id, DateTimeOffset.UnixEpoch.AddSeconds(position)) with
                {
                    Evidence = new MemoryEvidence { SourceType = "git", SourceId = citedCommit, Locator = path, Sha256 = hash }
                };

            var matching = Claim("matching", 0, digest);
            var mismatching = Claim("mismatching", 1, new string('0', 64));
            var removedDigest = TrustedVerificationIdentity.ClaimContentSha256(removedContent);
            var stale = Claim("removed", 2, removedDigest, "removed.txt#L1");
            var deferred = Claim("deferred", 3, digest);
            var owner = Claim("owner", -2, removedDigest, "removed.txt#L1") with
            {
                Kind = AgentMemoryKind.Correction,
                Authority = MemoryAuthority.OwnerCorrection
            };
            var foreign = Observation("verify/Project", "foreign", DateTimeOffset.UnixEpoch);
            string runId;
            await using (var accepting = new VerificationApp(connectionString, scope, fixture.Root))
            {
                using var client = accepting.CreateClient();
                await accepting.Services.GetRequiredService<DurableJobWorker>().StopAsync(CancellationToken.None);
                var token = await GetOperatorTokenAsync(client);
                using var noCookies = accepting.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var headerOnly = await PostScopeChangeAsync(noCookies, VerifyRoute, new { scope }, token);
                Assert.Equal(HttpStatusCode.BadRequest, headerOnly.StatusCode);
                using var cookieOnly = await client.PostAsJsonAsync(VerifyRoute, new { scope });
                Assert.Equal(HttpStatusCode.BadRequest, cookieOnly.StatusCode);
                foreach (var invalid in new[]
                {
                    new { scope, maxItems = 0 },
                    new { scope, maxItems = 1001 },
                    new { scope = "", maxItems = 1 },
                    new { scope = "personal", maxItems = 1 },
                    new { scope = "owner:test", maxItems = 1 },
                    new { scope = scope + " ", maxItems = 1 }
                })
                {
                    using var rejected = await PostScopeChangeAsync(client, VerifyRoute, invalid, token);
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                }

                var store = accepting.Services.GetRequiredService<IDocumentStore>();
                await using (var seed = store.LightweightSession())
                {
                    seed.Insert(matching, mismatching, stale, deferred, owner, foreign);
                    await seed.SaveChangesAsync();
                }

                runId = await QueueVerificationAsync(client, token, scope, 3);
                await using var query = store.QuerySession();
                var job = Assert.Single(await query.Query<DurableJob>().ToListAsync());
                Assert.Equal(new DurableJob(runId, DurableJobKind.VerifyScope, scope)
                {
                    MaxItems = 3,
                    AvailableAtUnixMilliseconds = job.AvailableAtUnixMilliseconds
                }, job);
                Assert.Null(await query.LoadAsync<MemoryMaintenanceRun>(runId));
            }

            await using var restarted = new VerificationApp(connectionString, scope, fixture.Root);
            using var fresh = restarted.CreateClient();
            var run = await WaitForRunAsync(fresh, scope, runId);
            Assert.Equal(MaintenanceRole.Verifier, run.Role);
            Assert.Equal(4, run.EligibleItems);
            Assert.Equal(3, run.ExaminedItems);
            Assert.Equal(1, run.ChangedItems);
            Assert.Equal(0, run.SupportedItems);
            Assert.Equal(1, run.StaleItems);
            Assert.Equal(2, run.UnavailableEvidenceItems);
            Assert.True(run.BudgetExhausted);
            Assert.Empty(await ReadAsync<MemoryMaintenanceRun[]>(fresh, RunsPath(foreign.Project)));

            var persisted = await ReadAsync<AgentMemoryRecord>(fresh, $"/api/memory/{stale.Id}");
            Assert.Equal(MemoryLifecycle.Stale, persisted.Lifecycle);
            Assert.Equal(MemoryVerification.Unverified, persisted.Verification);
            Assert.Equal(stale.Evidence, persisted.Evidence);
            var assessment = Assert.Single(await VerificationAssessmentsAsync(fresh, stale.Id));
            Assert.Equal(runId, assessment.RunId);
            Assert.Equal(stale.Id, assessment.ReportMemoryId);
            Assert.Equal(stale.Id, assessment.TargetMemoryId);
            Assert.Equal(VerificationExaminationStatus.Examined, assessment.Status);
            Assert.Equal(VerificationOutcome.Stale, assessment.Outcome);
            Assert.Equal(head, assessment.Evidence.SourceId);
            Assert.Equal("removed.txt", assessment.Evidence.Locator);
            var audit = Assert.Single(await ReadAsync<MemoryHistoryEntry[]>(fresh, $"/api/memory/{stale.Id}/history"));
            Assert.Equal(runId, audit.RunId);
            Assert.Equal(assessment.VerifierIdentity, audit.Actor);
            Assert.Contains(head, audit.Reason);
            Assert.Contains("removed.txt", audit.Reason);

            foreach (var present in new[] { matching, mismatching })
            {
                Assert.Equal(MemoryVerification.Unverified, present.Verification);
                var unavailable = Assert.Single(await VerificationAssessmentsAsync(fresh, present.Id));
                Assert.Equal(VerificationExaminationStatus.Unavailable, unavailable.Status);
                Assert.Null(unavailable.Outcome);
            }

            foreach (var unchanged in new[] { matching, mismatching, deferred, owner, foreign })
            {
                Assert.Equal(unchanged, await ReadAsync<AgentMemoryRecord>(fresh, $"/api/memory/{unchanged.Id}"));
                Assert.Empty(await ReadAsync<MemoryHistoryEntry[]>(fresh, $"/api/memory/{unchanged.Id}/history"));
            }
            Assert.Empty(await VerificationAssessmentsAsync(fresh, owner.Id));
        });
    }

    [PostgreSqlFact]
    public async Task Verify_scope_rejects_changes_during_examination_and_finishes_after_reader_failure()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            const string scope = "Verify/Race";
            var text = Observation(scope, "text", DateTimeOffset.UnixEpoch);
            var evidence = Observation(scope, "evidence", DateTimeOffset.UnixEpoch);
            var moved = Observation(scope, "moved", DateTimeOffset.UnixEpoch);
            var corrected = Observation(scope, "corrected", DateTimeOffset.UnixEpoch);
            var changed = new[]
            {
                text with { Text = "Updated after the examination began." },
                evidence with { Evidence = evidence.Evidence with { Locator = "changed" } },
                moved with { Project = "Verify/Moved" },
                corrected with { Lifecycle = MemoryLifecycle.Superseded }
            };

            var fail = false;
            IDocumentStore store = null!;
            async Task<IReadOnlyList<TrustedVerificationExamination>> Examine(
                string _, IReadOnlyList<AgentMemoryRecord> candidates, CancellationToken token)
            {
                if (fail)
                    throw new IOException("Synthetic reader failure");

                await using var concurrent = store.LightweightSession();
                foreach (var record in changed)
                    await concurrent.LoadAsync<AgentMemoryRecord>(record.Id, token);
                concurrent.Update(changed);
                await concurrent.SaveChangesAsync(token);
                return candidates.Select(candidate => new TrustedVerificationExamination
                {
                    ReportMemoryId = candidate.Id,
                    TargetMemoryId = candidate.Id,
                    Status = VerificationExaminationStatus.Examined,
                    Outcome = VerificationOutcome.Refutes,
                    VerifierIdentity = "test-verifier",
                    Evidence = candidate.Evidence,
                    ArtifactSha256 = new string('a', 64),
                    TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256(candidate.Text),
                    VerifierPolicyVersion = "test/v1",
                    ExaminedAtUtc = DateTimeOffset.UtcNow,
                    Explanation = "Synthetic refutation."
                }).ToArray();
            }

            await using var app = new VerificationApp(connectionString, scope, examine: Examine);
            using var client = app.CreateClient();
            store = app.Services.GetRequiredService<IDocumentStore>();
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(text, evidence, moved, corrected);
                await seed.SaveChangesAsync();
            }

            var token = await GetOperatorTokenAsync(client);
            var run = await WaitForRunAsync(client, scope, await QueueVerificationAsync(client, token, scope, 10));
            Assert.Equal(4, run.ExaminedItems);
            Assert.Equal(0, run.ChangedItems);
            foreach (var unchanged in changed)
            {
                Assert.Equal(unchanged, await ReadAsync<AgentMemoryRecord>(client, $"/api/memory/{unchanged.Id}"));
                var rejected = Assert.Single(await VerificationAssessmentsAsync(client, unchanged.Id));
                Assert.Equal(VerificationExaminationStatus.Rejected, rejected.Status);
                Assert.Null(rejected.Outcome);
                Assert.Empty(await ReadAsync<MemoryHistoryEntry[]>(client, $"/api/memory/{unchanged.Id}/history"));
            }

            fail = true;
            var failed = await WaitForRunAsync(client, scope, await QueueVerificationAsync(client, token, scope, 10));
            Assert.Equal(2, failed.EligibleItems);
            Assert.Equal(0, failed.ExaminedItems);
            Assert.Equal(0, failed.ChangedItems);
            Assert.Single(await VerificationAssessmentsAsync(client, text.Id));
        });
    }

    private static async Task<string> QueueVerificationAsync(HttpClient client, string token, string scope, int maxItems)
    {
        using var response = await PostScopeChangeAsync(client, VerifyRoute, new { scope, maxItems }, token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(RunsPath(scope), response.Headers.Location?.OriginalString);
        var runId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(runId));
        return runId;
    }

    private static Task<MemoryVerificationAssessment[]> VerificationAssessmentsAsync(HttpClient client, string memoryId) =>
        ReadAsync<MemoryVerificationAssessment[]>(client, $"/api/memory/{memoryId}/verification-assessments");

    private static async Task WithVerificationDatabaseAsync(Func<string, Task> test)
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        var database = $"mwb_verify_{Guid.NewGuid():N}";
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            await test(new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class VerificationApp(
        string connectionString, string scope, string? repositoryPath = null, ExamineRepositoryClaims? examine = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:workbench", connectionString);
            builder.UseSetting("Verifier:Enabled", "false");
            if (repositoryPath is not null)
                builder.UseSetting($"Verifier:ScopeRepositories:{scope}", repositoryPath);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new AddressFilter(IPAddress.Loopback));
                if (examine is not null)
                    services.AddSingleton(examine);
            });
        }
    }
}
