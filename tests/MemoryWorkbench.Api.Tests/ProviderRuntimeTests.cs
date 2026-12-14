using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [PostgreSqlFact]
    public async Task Jobs_pin_selection_across_batches_and_report_actual_quota_fallback()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            using var fixture = new RepositoryVerifierTests.RepositoryFixture();
            fixture.Write("claim.txt", "one\n");
            fixture.Commit();
            var claim = RepositoryVerifierTests.Claim("claim", "claim.txt#L1");
            var log = Path.Combine(fixture.Root, "calls");
            var gate = Path.Combine(fixture.Root, "continue");
            var primary = fixture.WriteCli($"""
                [ "$HOME" = "$PWD" ] && [ "$TMPDIR" = "$PWD" ] || exit 2
                case "$*" in *--disable-slash-commands*) exit 2 ;; esac
                echo primary >> '{log}'
                while [ ! -f '{gate}' ]; do sleep 0.05; done
                echo 'Error: Quota exceeded' >&2
                exit 1
                """);
            var agy = Path.Combine(fixture.Root, "agy");
            File.Move(primary, agy);
            var alternate = fixture.WriteCli($$"""
                prompt=$(cat)
                case "$*:$prompt" in
                  *--model=gpt-6.2-sol*":Assess each claim"*)
                    echo verification >> '{{log}}'
                    echo '[{"id":"{{claim.Id}}","outcome":"Supported","path":"claim.txt","firstLine":1,"lastLine":1,"quote":"one","rationale":"Exact match."}]' ;;
                  *--model=gpt-6.2-sol*) echo fallback >> '{{log}}'; echo '{}' ;;
                  *--model=gpt-13.2*) echo explicit >> '{{log}}'; echo '{}' ;;
                  *--model*) exit 2 ;;
                  *) echo default >> '{{log}}'; echo '{}' ;;
                esac
                """);

            await using var standalone = new StandaloneApp();
            await using var app = standalone.WithWebHostBuilder(builder => builder
                .UseSetting("ConnectionStrings:workbench", connectionString)
                .UseSetting("SemanticCurator:Enabled", "true")
                .UseSetting("SemanticCurator:Provider", "agy")
                .UseSetting("SemanticCurator:AllowedProviders", "agy,codex,copilot")
                .UseSetting("SemanticCurator:Executable", agy)
                .UseSetting("SemanticCurator:Model", "private-model")
                .UseSetting("Verifier:Enabled", "true")
                .UseSetting("Verifier:Provider", "agy")
                .UseSetting("Verifier:AllowedProviders", "agy,codex,copilot")
                .UseSetting("Verifier:Executable", agy)
                .UseSetting("Verifier:ScopeRepositories:example", fixture.Root)
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IStartupFilter>(new AddressFilter(IPAddress.Loopback));
                    services.AddSingleton(sp => new ProviderSettings(sp.GetRequiredService<IDocumentStore>(),
                        sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CliSemanticCuratorAdvisor>>())
                        {
                            Discover = (provider, path, _) =>
                            {
                                if (provider == "agy") return Task.FromResult(ModelCatalog.Unsupported);
                                if (provider == "codex") return Task.FromResult(new ModelCatalog(["gpt-6.2-sol", "gpt-6-luna"], "Fixture"));
                                Assert.Equal(alternate, path);
                                return Task.FromResult(new ModelCatalog(["gpt-13.2"], "Fixture"));
                            },
                            DefaultExecutable = provider => provider is "codex" or "copilot" ? alternate : "/missing"
                        });
                }));
            using var client = app.CreateClient();
            var token = await GetOperatorTokenAsync(client);
            await using (var seed = app.Services.GetRequiredService<IDocumentStore>().LightweightSession())
            {
                seed.Insert(claim);
                for (var i = 0; i < 13; i++)
                    seed.Insert(Observation("batch", $"item-{i}", DateTimeOffset.UtcNow.AddSeconds(-100 + i)));
                await seed.SaveChangesAsync();
            }

            async Task Save(string role, object settings)
            {
                using var result = await PutProviderSettingsAsync(client, role, token, JsonContent.Create(settings));
                result.EnsureSuccessStatusCode();
            }
            async Task<string> Queue(int maxItems)
            {
                using var result = await PostScopeChangeAsync(client, "/api/memory/tag-backfill", new { scope = "batch", maxItems }, token);
                result.EnsureSuccessStatusCode();
                return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;
            }
            var withFallback = new { provider = "agy", fallbackProvider = "codex", fallbackModel = "gpt-6.2-sol" };
            await Save("tags", withFallback);
            await Save("verifier", withFallback);
            var active = await Queue(13);
            try
            {
                for (var i = 0; i < 200 && !File.Exists(log); i++)
                    await Task.Delay(50);
                Assert.True(File.Exists(log));
                await Save("tags", new { provider = "codex" });
            }
            finally
            {
                File.WriteAllText(gate, "");
            }
            await WaitForRunAsync(client, "batch", active);
            Assert.Equal(["primary", "fallback", "fallback"], File.ReadAllLines(log));

            var verification = await QueueVerificationAsync(client, token, "example", 1);
            await WaitForRunAsync(client, "example", verification);
            var assessment = Assert.Single(await VerificationAssessmentsAsync(client, claim.Id));
            Assert.Equal("repository-verifier:codex:gpt-6.2-sol", assessment.VerifierIdentity);
            var dashboard = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            foreach (var role in new[] { "tagGeneration", "verifier" })
            {
                var attempt = dashboard.GetProperty(role).GetProperty("lastAttempt");
                Assert.Equal("codex", attempt.GetProperty("provider").GetString());
                Assert.Equal("gpt-6.2-sol", attempt.GetProperty("model").GetString());
                Assert.True(attempt.GetProperty("fallbackUsed").GetBoolean());
            }

            await WaitForRunAsync(client, "batch", await Queue(1));
            Assert.Equal(["primary", "fallback", "fallback", "primary", "verification", "default"], File.ReadAllLines(log));
            var next = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            Assert.False(next.GetProperty("tagGeneration").GetProperty("lastAttempt").GetProperty("fallbackUsed").GetBoolean());

            var explicitModel = new { provider = "copilot", model = "gpt-13.2" };
            await Save("tags", explicitModel);
            await Save("verifier", explicitModel);
            await WaitForRunAsync(client, "batch", await Queue(1));
            var selected = await app.Services.GetRequiredService<ProviderSettings>().VerifierAsync(default);
            await selected.ExamineAsync("example", [claim], default);
            Assert.Equal(["explicit", "explicit"], File.ReadAllLines(log)[^2..]);

            var copilot = new { provider = "copilot" };
            await Save("tags", copilot);
            await Save("verifier", copilot);
            await WaitForRunAsync(client, "batch", await Queue(1));
            var verifier = await app.Services.GetRequiredService<ProviderSettings>().VerifierAsync(default);
            await verifier.ExamineAsync("example", [claim], default);
            var current = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            foreach (var role in new[] { "tagGeneration", "verifier" })
            {
                var attempt = current.GetProperty(role).GetProperty("lastAttempt");
                Assert.Equal("copilot", attempt.GetProperty("provider").GetString());
                Assert.False(attempt.GetProperty("fallbackUsed").GetBoolean());
            }

            Assert.Equal(["explicit", "explicit", "default", "default"], File.ReadAllLines(log)[^4..]);

            // A saved choice must not bypass either role's subscription boundary.
            // Neither the synthetic custom executable nor a fallback should start.
            var config = app.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            var calls = File.ReadAllLines(log);
            var subscription = new { provider = "codex", fallbackProvider = "agy" };
            await Save("tags", subscription);
            await Save("verifier", subscription);
            config["SemanticCurator:CodexAuthFile"] = "/missing/auth.json";
            config["Verifier:CodexAuthFile"] = "/missing/auth.json";
            foreach (var role in new[] { "tags", "verifier" })
            {
                using var result = await PutProviderSettingsAsync(client, role, token, JsonContent.Create(subscription));
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            }
            await WaitForRunAsync(client, "batch", await Queue(1));
            var isolated = await app.Services.GetRequiredService<ProviderSettings>().VerifierAsync(default);
            Assert.Null(isolated.Route);
            await isolated.ExamineAsync("example", [claim], default);
            Assert.Equal(calls, File.ReadAllLines(log));
            var afterFailure = await client.GetStringAsync("/api/dashboard");
            Assert.DoesNotContain("/missing/auth.json", afterFailure);
        });
    }
}
