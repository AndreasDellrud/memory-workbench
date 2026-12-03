using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("move")]
    [InlineData("retire")]
    public async Task Browser_mutations_require_both_antiforgery_cookie_and_header(string action)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var client = app.CreateClient();
        var token = await GetOperatorTokenAsync(client);
        using var noCookies = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var route = "/api/memory/missing/" + action;
        using var headerOnly = await PostScopeChangeAsync(noCookies, route, new { sourceScope = "Project" }, token);
        Assert.Equal(HttpStatusCode.BadRequest, headerOnly.StatusCode);
        using var cookieOnly = await client.PostAsJsonAsync(route, new { sourceScope = "Project" });
        Assert.Equal(HttpStatusCode.BadRequest, cookieOnly.StatusCode);
        Assert.Contains("antiforgery", await cookieOnly.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("http://localhost", "192.0.2.10")]
    [InlineData("http://rebound.example", "127.0.0.1")]
    public async Task Network_and_host_must_both_be_loopback(string baseAddress, string remoteAddress)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Parse(remoteAddress));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress) });
        var token = await GetOperatorTokenAsync(client);
        using var response = await PostScopeChangeAsync(client, "/api/memory/missing/retire",
            new { sourceScope = "Project", reason = "Synthetic reason" }, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("retire")]
    public async Task Restricted_companions_cannot_manage_observations(string action)
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        using var response = await client.PostAsJsonAsync("/api/memory/missing/" + action,
            new { sourceScope = app.Project, targetScope = "personal", reason = "Synthetic reason" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Operator_can_move_and_retire_an_observation_with_exact_context_and_auditable_retries()
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.IPv6Loopback);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://[::1]") });
        var token = await GetOperatorTokenAsync(client);
        using var services = app.Services.CreateScope();
        var repository = services.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        var suffix = Guid.NewGuid().ToString("N");
        var project = "Team/Service-" + suffix;
        var targetScope = "owner:Ada-" + suffix;
        var now = DateTimeOffset.UtcNow;
        var original = (await repository.SubmitAsync(new AgentMemorySubmission
        {
            SubmissionId = "operator-test",
            Project = project,
            Text = "Scope test observation",
            SubmittedBy = "agent",
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence { SourceType = "test", SourceId = "source-a", Locator = "turn/42" }
        }, now, default)).Memory;
        await repository.RunMaintenanceAsync(new MemoryMaintenanceCommand("scope-test-" + suffix, project, MaintenanceRole.Curator, 10, now),
            new MemoryMaintenancePlanner(), default);
        Assert.Equal(original.Id, Assert.Single((await ContextAsync(project)).Memories).Id);

        var move = $"/api/memory/{original.Id}/move";
        var payload = new { sourceScope = project, sourceScopeKind = "Project", targetScope, targetScopeKind = "Owner", reason = "Corrected scope." };
        using var badKind = await PostScopeChangeAsync(client, move, payload with { targetScopeKind = "Project" }, token);
        Assert.Equal(HttpStatusCode.BadRequest, badKind.StatusCode);
        using var badScope = await PostScopeChangeAsync(client, move, payload with { targetScope = targetScope + " " }, token);
        Assert.Equal(HttpStatusCode.BadRequest, badScope.StatusCode);
        using var wrongSource = await PostScopeChangeAsync(client, move, payload with { sourceScope = project.ToLowerInvariant() }, token);
        Assert.Equal(HttpStatusCode.Conflict, wrongSource.StatusCode);
        using var missing = await PostScopeChangeAsync(client, "/api/memory/missing/move", payload, token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var moved = await PostScopeChangeAsync(client, move, payload, token);
        moved.EnsureSuccessStatusCode();
        var audit = (await moved.Content.ReadFromJsonAsync<MemoryHistoryEntry>(Json))!;
        Assert.True(moved.Headers.CacheControl!.NoStore);
        Assert.Equal(targetScope, audit.LinkedScope);
        Assert.Equal("local-operator", audit.Actor);
        using var retried = await PostScopeChangeAsync(client, move, payload, token);
        Assert.Equal(audit, await retried.Content.ReadFromJsonAsync<MemoryHistoryEntry>(Json));
        var oldContext = await ContextAsync(project);
        Assert.True(oldContext.Abstained);
        Assert.Empty(oldContext.Memories);
        Assert.Equal(original.Id, Assert.Single(oldContext.SupersededMemories).Id);
        var target = Assert.Single((await ContextAsync(targetScope)).Memories);
        Assert.Equal(audit.LinkedMemoryId, target.Id);
        Assert.Equal(original.Evidence, target.Evidence);
        Assert.Equal(MemoryAuthority.AgentObservation, target.Authority);
        Assert.Empty((await ContextAsync(targetScope.ToLowerInvariant())).Memories);
        var history = (await client.GetFromJsonAsync<MemoryHistoryEntry[]>($"/api/memory/{original.Id}/history", Json))!;
        Assert.Contains(audit, history);

        var retire = $"/api/memory/{target.Id}/retire";
        using var noReason = await PostScopeChangeAsync(client, retire, new { sourceScope = targetScope, reason = "  " }, token);
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        using var retired = await PostScopeChangeAsync(client, retire, new { sourceScope = targetScope, reason = "No longer relevant." }, token);
        retired.EnsureSuccessStatusCode();
        var retirement = (await retired.Content.ReadFromJsonAsync<MemoryHistoryEntry>(Json))!;
        Assert.Equal(MemoryLifecycle.Excluded, retirement.Lifecycle);
        Assert.Equal("No longer relevant.", retirement.Reason);
        Assert.Empty((await ContextAsync(targetScope)).Memories);
        var retained = (await client.GetFromJsonAsync<AgentMemoryRecord>($"/api/memory/{target.Id}", Json))!;
        Assert.Equal(MemoryLifecycle.Excluded, retained.Lifecycle);
        Assert.Equal(original.Evidence, retained.Evidence);

        async Task<ProjectKnowledgeContext> ContextAsync(string scope) =>
            (await client.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?scope=" + Uri.EscapeDataString(scope), Json))!;
    }

    private static WebApplicationFactory<Program> WithOperatorAddress(StandaloneApp app, IPAddress address) =>
        app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new AddressFilter(address))));

    private static async Task<string> GetOperatorTokenAsync(HttpClient client)
    {
        var document = await client.GetFromJsonAsync<JsonElement>("/api/antiforgery");
        return document.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> PostScopeChangeAsync(HttpClient client, string path, object payload, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        request.Headers.Add("RequestVerificationToken", token);
        return await client.SendAsync(request);
    }
}
