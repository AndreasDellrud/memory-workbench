using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string ProviderSettingsPath = "/api/operator/providers/";

    [Theory]
    [InlineData("curator")]
    [InlineData("tags")]
    [InlineData("verifier")]
    public async Task Provider_settings_require_both_antiforgery_cookie_and_header(string role)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var client = app.CreateClient();
        using var noCookies = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var token = await GetOperatorTokenAsync(client);
        var route = ProviderSettingsPath + role;

        using var cookieOnly = await client.PutAsJsonAsync(route, new { provider = "codex" });
        using var headerOnly = await PutProviderSettingsAsync(noCookies, role, token, JsonContent.Create(new { provider = "codex" }));
        Assert.Equal(HttpStatusCode.BadRequest, cookieOnly.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, headerOnly.StatusCode);
        Assert.Contains("antiforgery", await cookieOnly.Content.ReadAsStringAsync());
        Assert.Contains("antiforgery", await headerOnly.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("http://localhost", "192.0.2.10")]
    [InlineData("http://rebound.example", "127.0.0.1")]
    public async Task Provider_settings_require_an_allowed_host_and_loopback_client(string baseAddress, string remoteAddress)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Parse(remoteAddress));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress) });
        var token = await GetOperatorTokenAsync(client);

        using var response = await PutProviderSettingsAsync(client, "curator", token, JsonContent.Create(new { provider = "codex" }));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("curator")]
    [InlineData("tags")]
    [InlineData("verifier")]
    public async Task Restricted_companions_cannot_change_provider_settings(string role)
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        using var response = await client.PutAsJsonAsync(ProviderSettingsPath + role, new { provider = "codex" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Provider_settings_validate_role_allowlists_models_and_request_fields()
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithProviderSettings(standalone,
            "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1");
        using var client = app.CreateClient();
        var token = await GetOperatorTokenAsync(client);
        (string Role, string Payload)[] invalid =
        [
            ("curator", """{}"""),
            ("curator", """{"provider":null}"""),
            ("curator", """{"provider":""}"""),
            ("curator", """{"provider":"unknown-provider"}"""),
            ("curator", """{"provider":"copilot"}"""),
            ("verifier", """{"provider":"agy"}"""),
            ("curator", """{"provider":"codex","model":"unlisted-model"}"""),
            ("curator", """{"provider":"agy","model":"gpt-6.2-sol"}"""),
            ("curator", """{"provider":"codex","fallbackProvider":"copilot"}"""),
            ("verifier", """{"provider":"copilot","fallbackProvider":"agy"}"""),
            ("curator", """{"provider":"codex","fallbackProvider":"codex"}"""),
            ("verifier", """{"provider":"copilot","fallbackModel":"gpt-6.2-sol"}"""),
            ("verifier", """{"provider":"copilot","fallbackProvider":"codex","fallbackModel":"unlisted-model"}"""),
            ("curator", """{"provider":"codex","executable":"/private/executable"}"""),
            ("curator", """{"provider":"codex","args":["private-argument"]}"""),
            ("curator", """{"provider":"codex","apiKey":"private-api-key"}"""),
            ("verifier", """{"provider":"codex","enabled":true}"""),
            ("verifier", """{"provider":"codex","scopeRepositories":{"Synthetic":"/private/checkout"}}"""),
            ("curator", """{"provider":"agy","provider":"codex"}"""),
            ("curator", "{")
        ];
        foreach (var (role, payload) in invalid)
        {
            using var response = await PutProviderSettingsAsync(client, role, token,
                new StringContent(payload, Encoding.UTF8, "application/json"));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
                $"Expected 400 for {role} with {payload}, received {(int)response.StatusCode}.");
            Assert.DoesNotContain("private", await response.Content.ReadAsStringAsync());
        }

        using var unknownRole = await PutProviderSettingsAsync(client, "unknown", token,
            JsonContent.Create(new { provider = "codex" }));
        Assert.Equal(HttpStatusCode.NotFound, unknownRole.StatusCode);

        using var unsupportedContent = await PutProviderSettingsAsync(client, "curator", token,
            new StringContent("""{"provider":"codex"}"""));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupportedContent.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Provider_settings_preserve_legacy_tag_model_and_fallback_when_assessment_changes_first()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            await using var standalone = new StandaloneApp();
            await using var app = WithProviderSettings(standalone, connectionString);
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Add("X-Provider-Picker", "open");
            await using (var seed = app.Services.GetRequiredService<IDocumentStore>().LightweightSession())
            {
                seed.Insert(new ProviderPreference("curator", "agy", null, "codex", "gpt-6.2-sol"));
                await seed.SaveChangesAsync();
            }
            var before = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            foreach (var key in new[] { "semanticCurator", "tagGeneration" })
                AssertProviderSelection(before.GetProperty(key), "agy", null, "codex", "gpt-6.2-sol");

            using var saved = await PutProviderSettingsAsync(client, "curator", await GetOperatorTokenAsync(client),
                JsonContent.Create(new { provider = "codex", model = "gpt-6-luna" }));
            saved.EnsureSuccessStatusCode();
            var after = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            AssertProviderSelection(after.GetProperty("semanticCurator"), "codex", "gpt-6-luna");
            AssertProviderSelection(after.GetProperty("tagGeneration"), "agy", null, "codex", "gpt-6.2-sol");
        });
    }

    [PostgreSqlFact]
    public async Task Provider_settings_save_independently_and_survive_restart()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            await using var standalone = new StandaloneApp();
            await using (var app = WithProviderSettings(standalone, connectionString))
            {
                using var client = app.CreateClient();
                client.DefaultRequestHeaders.Add("X-Provider-Picker", "open");
                var token = await GetOperatorTokenAsync(client);
                using var initial = await PutProviderSettingsAsync(client, "verifier", token,
                    JsonContent.Create(new { provider = "codex" }));
                initial.EnsureSuccessStatusCode();
                var baseline = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
                AssertProviderSelection(baseline.GetProperty("semanticCurator"), "agy");
                AssertProviderSelection(baseline.GetProperty("verifier"), "codex");

                using var curator = await PutProviderSettingsAsync(client, "curator", token,
                    JsonContent.Create(new { provider = "codex", model = "gpt-6.2-sol", fallbackProvider = "agy" }));
                Assert.Equal(HttpStatusCode.OK, curator.StatusCode);
                var afterCurator = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
                AssertProviderSelection(afterCurator.GetProperty("semanticCurator"), "codex", "gpt-6.2-sol", "agy");
                AssertProviderSelection(afterCurator.GetProperty("verifier"), "codex");

                using var verifier = await PutProviderSettingsAsync(client, "verifier", token,
                    JsonContent.Create(new { provider = "copilot", fallbackProvider = "codex", fallbackModel = "gpt-6.2-sol" }));
                Assert.Equal(HttpStatusCode.OK, verifier.StatusCode);
                var afterVerifier = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
                AssertProviderSelection(afterVerifier.GetProperty("semanticCurator"), "codex", "gpt-6.2-sol", "agy");
                AssertProviderSelection(afterVerifier.GetProperty("verifier"), "copilot",
                    fallbackProvider: "codex", fallbackModel: "gpt-6.2-sol");
            }

            await using (var tightened = WithProviderSettings(standalone, connectionString).WithWebHostBuilder(builder => builder
                .UseSetting("SemanticCurator:AllowedProviders:0", "codex")
                .UseSetting("Verifier:AllowedProviders:0", "codex")
                .UseSetting("Verifier:Enabled", "true")
                .UseSetting("Verifier:Executable", Environment.ProcessPath)))
            {
                using var restricted = tightened.CreateClient();
                restricted.DefaultRequestHeaders.Add("X-Provider-Picker", "open");
                var status = await restricted.GetFromJsonAsync<JsonElement>("/api/dashboard");
                var curator = status.GetProperty("semanticCurator");
                AssertProviderSelection(curator, "codex", "gpt-6.2-sol", "agy");
                Assert.True(curator.GetProperty("stale").GetBoolean());
                Assert.Equal("codex", Assert.Single(curator.GetProperty("allowedProviders").EnumerateArray()).GetString());
                var verifier = status.GetProperty("verifier");
                Assert.False(verifier.GetProperty("active").GetBoolean());
                Assert.Equal("copilot", verifier.GetProperty("provider").GetString());
                Assert.True(verifier.GetProperty("stale").GetBoolean());
                Assert.Contains("No valid provider", verifier.GetProperty("reason").GetString());
            }

            await using var restarted = WithProviderSettings(standalone, connectionString);
            using var fresh = restarted.CreateClient();
            fresh.DefaultRequestHeaders.Add("X-Provider-Picker", "open");
            var reloaded = await fresh.GetFromJsonAsync<JsonElement>("/api/dashboard");
            AssertProviderSelection(reloaded.GetProperty("semanticCurator"), "codex", "gpt-6.2-sol", "agy");
            AssertProviderSelection(reloaded.GetProperty("verifier"), "copilot",
                fallbackProvider: "codex", fallbackModel: "gpt-6.2-sol");
            Assert.Equal(1, reloaded.GetProperty("verifier").GetProperty("mappedScopeCount").GetInt32());

            var freshToken = await GetOperatorTokenAsync(fresh);
            using var reset = await PutProviderSettingsAsync(fresh, "curator", freshToken,
                JsonContent.Create(new { provider = "codex", model = (string?)null, fallbackProvider = (string?)null, fallbackModel = (string?)null }));
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
            var afterReset = await fresh.GetFromJsonAsync<JsonElement>("/api/dashboard");
            AssertProviderSelection(afterReset.GetProperty("semanticCurator"), "codex");
            AssertProviderSelection(afterReset.GetProperty("verifier"), "copilot",
                fallbackProvider: "codex", fallbackModel: "gpt-6.2-sol");
        });
    }

    private static WebApplicationFactory<Program> WithProviderSettings(StandaloneApp standalone, string connectionString) =>
        standalone.WithWebHostBuilder(builder => builder
            .UseSetting("ConnectionStrings:workbench", connectionString)
            .UseSetting("SemanticCurator:Executables:agy", Environment.ProcessPath)
            .UseSetting("SemanticCurator:Executables:codex", Environment.ProcessPath)
            .UseSetting("Verifier:Executables:codex", Environment.ProcessPath)
            .UseSetting("SemanticCurator:Enabled", "false")
            .UseSetting("SemanticCurator:Provider", "agy")
            .UseSetting("SemanticCurator:AllowedProviders", "agy,codex")
            .UseSetting("Verifier:Enabled", "false")
            .UseSetting("Verifier:Provider", "copilot")
            .UseSetting("Verifier:Executable", Environment.ProcessPath)
            .UseSetting("Verifier:AllowedProviders", "copilot,codex")
            .UseSetting("Verifier:ScopeRepositories:Synthetic", "/private/checkout")
            .ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new AddressFilter(IPAddress.Loopback));
                services.AddSingleton(sp => new MemoryWorkbench.Api.Jobs.ProviderSettings(sp.GetRequiredService<Marten.IDocumentStore>(),
                    sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MemoryWorkbench.Api.Jobs.CliSemanticCuratorAdvisor>>())
                    { Discover = (provider, _, _) => Task.FromResult(provider == "codex"
                        ? new MemoryWorkbench.Api.Jobs.ModelCatalog(["gpt-6.2-sol", "gpt-6-luna"], "Fixture")
                        : MemoryWorkbench.Api.Jobs.ModelCatalog.Unsupported) });
            }));

    private static async Task<HttpResponseMessage> PutProviderSettingsAsync(
        HttpClient client, string role, string token, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, ProviderSettingsPath + role) { Content = content };
        request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request);
    }

    private static void AssertProviderSelection(JsonElement status, string provider, string? model = null,
        string? fallbackProvider = null, string? fallbackModel = null)
    {
        Assert.Equal(provider, status.GetProperty("provider").GetString());
        Assert.Equal(model, status.GetProperty("model").GetString());
        Assert.Equal(fallbackProvider, status.GetProperty("fallbackProvider").GetString());
        Assert.Equal(fallbackModel, status.GetProperty("fallbackModel").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastAttempt").ValueKind);
    }
}
