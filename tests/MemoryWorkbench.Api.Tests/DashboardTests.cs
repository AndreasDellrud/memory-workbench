using System.Text.Json;
using Marten;
using MemoryWorkbench.Api.Jobs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [PostgreSqlFact]
    public async Task Dashboard_reports_curator_selection_and_hides_raw_configuration()
    {
        var fakeExecutable = Environment.ProcessPath!;

        await using var standalone = new StandaloneApp();
        foreach (var (enabled, provider, allowlist, active, expectedProvider, reason) in new[]
        {
            (true, "copilot", "copilot", true, "copilot", null),
            (true, "copilot", "agy,codex", false, "copilot", "outside"),
            (true, "private-provider-value", "agy,private-provider-value", false, null, "Unknown"),
            (false, "agy", "agy,codex", false, "agy", "Disabled")
        })
        {
            await using var app = standalone.WithWebHostBuilder(webHost => webHost
                .UseSetting("Verifier:Enabled", enabled.ToString())
                .UseSetting("Verifier:Provider", provider)
                .UseSetting("Verifier:AllowedProviders", allowlist)
                .UseSetting("Verifier:Executable", fakeExecutable)
                .UseSetting("Verifier:ScopeRepositories:Example", "/private/checkout")
                .UseSetting("SemanticCurator:Enabled", enabled.ToString())
                .UseSetting("SemanticCurator:Provider", provider)
                .UseSetting("SemanticCurator:AllowedProviders", allowlist)
                .UseSetting("SemanticCurator:Executable", "/private/executable")
                .UseSetting("SemanticCurator:Model", "private-model-value")
                .UseSetting("COPILOT_GITHUB_TOKEN", "private-token-value")
                .ConfigureServices(services =>
                {
                    services.AddSingleton(sp => new ProviderSettings(sp.GetRequiredService<IDocumentStore>(),
                        sp.GetRequiredService<IConfiguration>(),
                        sp.GetRequiredService<ILogger<CliSemanticCuratorAdvisor>>())
                        { DefaultExecutable = _ => fakeExecutable, Discover = (_, _) => Task.FromResult(ModelCatalog.Unsupported) });
                }));
            using var client = app.CreateClient();
            using var response = await client.GetAsync("/api/dashboard");
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("sources").ValueKind);
            var verifier = json.RootElement.GetProperty("verifier");
            Assert.Equal(active, verifier.GetProperty("active").GetBoolean());
            Assert.Equal(enabled, verifier.GetProperty("enabled").GetBoolean());
            Assert.Equal(expectedProvider, verifier.GetProperty("provider").GetString());
            Assert.Equal(1, verifier.GetProperty("mappedScopeCount").GetInt32());
            var status = json.RootElement.GetProperty("semanticCurator");
            Assert.Equal(enabled, status.GetProperty("enabled").GetBoolean());
            Assert.False(status.GetProperty("active").GetBoolean());
            Assert.Equal(expectedProvider, status.GetProperty("provider").GetString());
            var allowedProviders = allowlist.Split(',').Where(value => value != "private-provider-value").ToArray();
            foreach (var role in new[] { status, verifier })
            {
                Assert.Equal(allowedProviders,
                    role.GetProperty("allowedProviders").EnumerateArray().Select(value => value.GetString()));
                var providers = role.GetProperty("providers").EnumerateArray().ToArray();
                Assert.Equal(new[] { "agy", "codex", "copilot" },
                    providers.Select(entry => entry.GetProperty("id").GetString()).Order());
                foreach (var entry in providers)
                {
                    Assert.Equal(JsonValueKind.String, entry.GetProperty("discovery").ValueKind);
                    var available = entry.GetProperty("available").GetBoolean();
                    var explanation = entry.GetProperty("reason").GetString();
                    if (!allowedProviders.Contains(entry.GetProperty("id").GetString()))
                        Assert.False(available);
                    if (!available)
                        Assert.False(string.IsNullOrWhiteSpace(explanation));
                }
                Assert.False(role.GetProperty("stale").GetBoolean());
                Assert.False(role.GetProperty("fallbackModelHidden").GetBoolean());
                if (!enabled)
                    Assert.Contains("Disabled", role.GetProperty("reason").GetString());

                var models = role.GetProperty("models");
                Assert.Equal(allowedProviders.Order(), models.EnumerateObject().Select(entry => entry.Name).Order());
                foreach (var allowedProvider in allowedProviders)
                    Assert.Equal(JsonValueKind.Array, models.GetProperty(allowedProvider).ValueKind);
                if (allowedProviders.Contains("codex"))
                    Assert.Contains(models.GetProperty("codex").EnumerateArray(),
                        model => model.GetString() == "gpt-6.2-sol");

                Assert.Equal(JsonValueKind.Null, role.GetProperty("model").ValueKind);
                Assert.Equal(JsonValueKind.Null, role.GetProperty("fallbackProvider").ValueKind);
                Assert.Equal(JsonValueKind.Null, role.GetProperty("fallbackModel").ValueKind);
                Assert.Equal(JsonValueKind.Null, role.GetProperty("lastAttempt").ValueKind);
            }
            if (reason is null)
                Assert.Contains("Not installed", status.GetProperty("reason").GetString());
            else
                Assert.Contains(reason, status.GetProperty("reason").GetString());
            Assert.DoesNotContain("private", body);
        }
    }
}
