using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string TagMergeRoute = "/api/memory/tags/merge";

    [Theory]
    [InlineData(null, "old", "new", null)]
    [InlineData(" Project", "old", "new", null)]
    [InlineData("Project", null, "new", null)]
    [InlineData("Project", "old", null, null)]
    [InlineData("Project", "old,other", "new", null)]
    [InlineData("Project", "old", "bad tag", null)]
    [InlineData("Project", " OLD ", "old", null)]
    [InlineData("Project", "old", "new", "bad\0reason")]
    public async Task Tag_merge_rejects_invalid_input(string? scope, string? sourceTag, string? targetTag, string? reason)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var client = app.CreateClient();
        var token = await GetOperatorTokenAsync(client);
        using var response = await PostScopeChangeAsync(client, TagMergeRoute, new { scope, sourceTag, targetTag, reason }, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("antiforgery", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Tag_merge_requires_both_antiforgery_cookie_and_header()
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var client = app.CreateClient();
        using var noCookies = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var token = await GetOperatorTokenAsync(client);
        var payload = new { scope = "Project", sourceTag = "old", targetTag = "new" };

        using var headerOnly = await PostScopeChangeAsync(noCookies, TagMergeRoute, payload, token);
        using var cookieOnly = await client.PostAsJsonAsync(TagMergeRoute, payload);
        foreach (var response in new[] { headerOnly, cookieOnly })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("http://localhost", "192.0.2.10")]
    [InlineData("http://rebound.example", "127.0.0.1")]
    public async Task Tag_merge_requires_local_operator_host_and_address(string baseAddress, string remoteAddress)
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Parse(remoteAddress));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress) });
        var token = await GetOperatorTokenAsync(client);

        using var response = await PostScopeChangeAsync(client, TagMergeRoute,
            new { scope = "Project", sourceTag = "old", targetTag = "new" }, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Tag_merge_is_forbidden_for_restricted_companions()
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        using var response = await client.PostAsJsonAsync(TagMergeRoute,
            new { scope = app.Project, sourceTag = "old", targetTag = "new" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Tag_merge_returns_the_number_of_updates_in_the_exact_scope()
    {
        await using var standalone = new StandaloneApp();
        await using var app = WithOperatorAddress(standalone, IPAddress.Loopback);
        using var client = app.CreateClient();
        var token = await GetOperatorTokenAsync(client);
        using var services = app.Services.CreateScope();
        var repository = services.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        var scope = "Team/Service-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var original = await SubmitActiveAsync(scope);
        var sibling = await SubmitActiveAsync(scope.ToLowerInvariant());
        var payload = new { scope, sourceTag = " OLD ", targetTag = " New " };

        using var response = await PostScopeChangeAsync(client, TagMergeRoute, payload, token);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updatedCount").GetInt32());
        Assert.Equal(new[] { "new" }, (await repository.GetAsync(original.Id, default))!.Tags);
        Assert.Equal(new[] { "old" }, (await repository.GetAsync(sibling.Id, default))!.Tags);

        using var repeated = await PostScopeChangeAsync(client, TagMergeRoute, payload, token);
        repeated.EnsureSuccessStatusCode();
        Assert.Equal(0, (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updatedCount").GetInt32());

        async Task<AgentMemoryRecord> SubmitActiveAsync(string project)
        {
            var (memory, _, _) = await repository.SubmitAsync(new AgentMemorySubmission
            {
                SubmissionId = "merge-api",
                Project = project,
                Text = "Tag merge test observation",
                SubmittedBy = "agent",
                Kind = AgentMemoryKind.Observation,
                Evidence = new MemoryEvidence { SourceType = "test", SourceId = "source-a", Locator = "turn/42" },
                Tags = ["old"]
            }, now, default);
            await repository.RunMaintenanceAsync(new MemoryMaintenanceCommand(
                "merge-api:" + project, project, MaintenanceRole.Curator, 10, now), new MemoryMaintenancePlanner(), default);
            return memory;
        }
    }
}
