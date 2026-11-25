using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private static CompanionApp McpApp(bool failRepository = false) => new(
        configureSettings: settings => settings["CompanionAccess:Grants:0:ReadOnlyMcp"] = "true",
        failRepository: failRepository);

    private static Task<McpClient> ConnectMcp(HttpClient http) => McpClient.CreateAsync(
        new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, http), cancellationToken: new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

    [Theory]
    [InlineData(null, null, HttpStatusCode.Unauthorized)]
    [InlineData("true", "wrong", HttpStatusCode.Unauthorized)]
    [InlineData(null, Token, HttpStatusCode.Forbidden)]
    [InlineData("false", Token, HttpStatusCode.Forbidden)]
    public async Task Mcp_requires_bearer_and_explicit_per_grant_opt_in(string? optIn, string? token, HttpStatusCode expected)
    {
        await using var app = new CompanionApp(configureSettings: s => { if (optIn is not null) s["CompanionAccess:Grants:0:ReadOnlyMcp"] = optIn; });
        using var http = app.CreateClient();
        if (token is not null) http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var response = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" });
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("")]
    public void Malformed_mcp_opt_in_fails_startup_without_echoing_configuration(string value)
    {
        var settings = Settings("synthetic");
        settings["CompanionAccess:Grants:0:ReadOnlyMcp"] = value;
        Assert.Throws<InvalidOperationException>(() => new MemoryWorkbench.Api.CompanionAccess(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_json_boolean_opt_in_matches_environment_configuration(bool enabled)
    {
        var settings = Settings("synthetic").ToDictionary(p => p.Key, p => (object?)p.Value);
        settings["CompanionAccess:Grants:0:ReadOnlyMcp"] = enabled;
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(settings));
        var access = new MemoryWorkbench.Api.CompanionAccess(new ConfigurationBuilder().AddJsonStream(input).Build());
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Method = "POST";
        context.Request.Path = "/mcp";
        context.Request.Headers.Authorization = "Bearer " + Token;
        var called = false;
        await access.InvokeAsync(context, _ => { called = true; return Task.CompletedTask; });
        Assert.Equal(enabled, called);
        Assert.Equal(enabled ? 200 : 403, context.Response.StatusCode);
    }

    [Fact]
    public async Task Official_client_initializes_lists_only_reader_and_cannot_invoke_mutation()
    {
        await using var app = McpApp(failRepository: true);
        using var http = AuthorizedClient(app);
        await using var client = await ConnectMcp(http);
        Assert.Equal("get_project_context", Assert.Single(await client.ListToolsAsync()).Name);
        try
        {
            var mutation = await client.CallToolAsync("submit_memory_observation", new Dictionary<string, object?> { ["text"] = "sentinel-private-argument" });
            Assert.True(mutation.IsError);
            Assert.DoesNotContain("sentinel-private-argument", JsonSerializer.Serialize(mutation));
        }
        catch (McpException error) { Assert.DoesNotContain("sentinel-private-argument", error.Message); }
        var failed = await client.CallToolAsync("get_project_context", new Dictionary<string, object?> { ["project"] = app.Project });
        Assert.True(failed.IsError);
        Assert.Null(failed.StructuredContent);
        Assert.DoesNotContain("synthetic-private-database-detail", JsonSerializer.Serialize(failed));
        Assert.Contains("error", Assert.IsType<TextContentBlock>(Assert.Single(failed.Content)).Text);
    }

    [Fact]
    public async Task Standalone_official_client_retains_both_tools()
    {
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:workbench", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused"));
        using var http = app.CreateClient();
        await using var client = await ConnectMcp(http);
        Assert.Equal(new[] { "get_project_context", "submit_memory_observation" }, (await client.ListToolsAsync()).Select(t => t.Name).Order());
    }

    [PostgreSqlFact]
    public async Task Official_client_reads_scoped_context_abstains_and_denies_other_projects_and_sources()
    {
        await using var app = McpApp();
        using var http = AuthorizedClient(app);
        await using var client = await ConnectMcp(http);
        var empty = await ReadContext(client, app.Project);
        Assert.False(empty.IsError ?? false);
        Assert.True(empty.StructuredContent!.Value.GetProperty("abstained").GetBoolean());
        using var scope = app.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        await repository.SubmitAsync(Observation(app.Project, "mcp-approved"), DateTimeOffset.UtcNow, default);
        await Curate(repository, app.Project);
        var approved = await ReadContext(client, app.Project);
        Assert.False(approved.IsError ?? false);
        Assert.Contains("source-a", approved.StructuredContent!.Value.GetRawText());
        var denied = await ReadContext(client, "sentinel-other-project");
        AssertDenied(denied, "403");
        Assert.DoesNotContain("sentinel-other-project", JsonSerializer.Serialize(denied));
        await repository.SubmitAsync(Observation(app.Project, "mcp-foreign") with
        { Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "sentinel-private-source", Locator = "turn/9" } }, DateTimeOffset.UtcNow, default);
        AssertDenied(await ReadContext(client, app.Project), "403");
    }

    [PostgreSqlFact]
    public async Task Mcp_denies_unresolved_references_and_record_overflow_without_context()
    {
        await using var app = McpApp();
        using var http = AuthorizedClient(app);
        await using var client = await ConnectMcp(http);
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var record = AgentMemoryFactory.Create(Observation(app.Project, "mcp-dangling"), DateTimeOffset.UtcNow) with { RelatedMemoryId = "sentinel-unresolved" };
        await using (var session = store.LightweightSession()) { session.Store(record); await session.SaveChangesAsync(); }
        AssertDenied(await ReadContext(client, app.Project), "403");
        await using (var session = store.LightweightSession())
        {
            _ = await session.LoadAsync<AgentMemoryRecord>(record.Id);
            session.Store(record with { RelatedMemoryId = null });
            for (var i = 0; i < 100; i++) session.Store(AgentMemoryFactory.Create(Observation(app.Project, "overflow-" + i), DateTimeOffset.UtcNow));
            await session.SaveChangesAsync();
        }
        AssertDenied(await ReadContext(client, app.Project), "413");
    }

    [PostgreSqlFact]
    public async Task Mcp_counts_actual_utf8_protocol_duplication_in_response_budget()
    {
        await using var app = McpApp();
        var wire = new McpWireCapture();
        using var http = app.CreateDefaultClient(wire);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        await using var client = await ConnectMcp(http);
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var record = AgentMemoryFactory.Create(Observation(app.Project, "mcp-bytes"), DateTimeOffset.UtcNow) with
        { Text = string.Concat(Enumerable.Repeat("界😀", 7000)), Lifecycle = MemoryLifecycle.Superseded };
        await using (var session = store.LightweightSession()) { session.Store(record); await session.SaveChangesAsync(); }
        using var rest = await http.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.OK, rest.StatusCode);
        Assert.True((await rest.Content.ReadAsByteArrayAsync()).Length < MemoryWorkbench.Api.CompanionAccess.MaximumContextBytes);
        AssertDenied(await ReadContext(client, app.Project), "413");
        Assert.All(wire.ResponseSizes, size => Assert.InRange(size, 0, MemoryWorkbench.Api.CompanionAccess.MaximumContextBytes));
    }

    [PostgreSqlFact]
    public async Task Near_limit_mcp_response_stays_within_wire_budget_then_denies_whole_context()
    {
        await using var app = McpApp();
        var wire = new McpWireCapture();
        using var http = app.CreateDefaultClient(wire);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        await using var client = await ConnectMcp(http);
        var record = AgentMemoryFactory.Create(Observation(app.Project, "mcp-wire-edge"), DateTimeOffset.UtcNow) with
        { Text = "x", Lifecycle = MemoryLifecycle.Superseded };
        await Store(app.Services, [], [record]);
        Assert.False((await ReadContext(client, app.Project)).IsError ?? false);
        var overhead = wire.ResponseSizes.Last();
        var padding = (MemoryWorkbench.Api.CompanionAccess.MaximumContextBytes - 1536 - overhead) / 2;
        await Store(app.Services, [], [record with { Text = new string('x', padding) }]);
        Assert.False((await ReadContext(client, app.Project)).IsError ?? false);
        Assert.InRange(wire.ResponseSizes.Last(), MemoryWorkbench.Api.CompanionAccess.MaximumContextBytes - 2048,
            MemoryWorkbench.Api.CompanionAccess.MaximumContextBytes);
        await Store(app.Services, [], [record with { Text = new string('x', padding + 2048) }]);
        AssertDenied(await ReadContext(client, app.Project), "413");
        Assert.True(wire.ResponseSizes.Last() < 1024);
    }

    [PostgreSqlFact]
    public async Task Each_mcp_request_uses_its_current_credential_grant_without_session_authority()
    {
        const string otherToken = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string otherProject = "synthetic-second-grant";
        await using var app = new CompanionApp(configureSettings: settings =>
        {
            settings["CompanionAccess:Grants:0:ReadOnlyMcp"] = "true";
            settings["CompanionAccess:Grants:1:Caller"] = "other-caller";
            settings["CompanionAccess:Grants:1:Project"] = otherProject;
            settings["CompanionAccess:Grants:1:SourceIds:0"] = "source-b";
            settings["CompanionAccess:Grants:1:TokenSha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(otherToken)));
            settings["CompanionAccess:Grants:1:ReadOnlyMcp"] = "true";
        });
        using var http = AuthorizedClient(app);
        await using var client = await ConnectMcp(http);
        Assert.False((await ReadContext(client, app.Project)).IsError ?? false);
        http.DefaultRequestHeaders.Authorization = new("Bearer", otherToken);
        AssertDenied(await ReadContext(client, app.Project), "403");
        Assert.False((await ReadContext(client, otherProject)).IsError ?? false);
        http.DefaultRequestHeaders.Authorization = new("Bearer", new string('f', 64));
        await Assert.ThrowsAnyAsync<Exception>(() => ReadContext(client, otherProject));
    }

    [Theory]
    [InlineData("GET", "/mcp")]
    [InlineData("DELETE", "/mcp")]
    [InlineData("POST", "/mcp/")]
    [InlineData("POST", "/mcp/sse")]
    public async Task Mcp_opt_in_does_not_open_alternate_transport_paths(string method, string path)
    {
        await using var app = McpApp();
        using var http = AuthorizedClient(app);
        using var response = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [PostgreSqlFact]
    public async Task Ambiguous_mcp_project_arguments_cannot_bypass_the_grant()
    {
        await using var app = McpApp();
        using var http = AuthorizedClient(app);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        http.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
        foreach (var arguments in new[]
        {
            "{}", "{\"project\":23}",
            "{\"project\":\"" + app.Project + "\",\"project\":\"sentinel-forbidden-project\"}",
            "{\"project\":\"sentinel-forbidden-project\",\"project\":\"" + app.Project + "\"}"
        })
        {
            using var response = await http.PostAsync("/mcp", new StringContent(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"get_project_context\",\"arguments\":" + arguments + "}}", Encoding.UTF8, "application/json"));
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("sentinel-forbidden-project", body);
            // A parser may reject duplicates or retain one value. Any successful context is
            // still checked against the authenticated grant, never against another source.
            if (body.Contains("structuredContent", StringComparison.Ordinal))
                Assert.Contains(app.Project, body);
        }
    }

    private sealed class McpWireCapture : DelegatingHandler
    {
        public List<int> ResponseSizes { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            ResponseSizes.Add((await response.Content.ReadAsByteArrayAsync(token)).Length);
            return response;
        }
    }

    private static Task<CallToolResult> ReadContext(McpClient client, string project) => client.CallToolAsync(
        "get_project_context", new Dictionary<string, object?> { ["project"] = project }, cancellationToken: new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token).AsTask();

    private static void AssertDenied(CallToolResult result, string code)
    {
        Assert.True(result.IsError);
        Assert.Null(result.StructuredContent);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains(code, text);
        Assert.DoesNotContain("sentinel", text);
        Assert.DoesNotContain("界", text);
    }
}
