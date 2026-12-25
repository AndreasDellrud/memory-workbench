using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer wrong")]
    [InlineData("Bearer ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")]
    public async Task Missing_or_invalid_credentials_are_denied_before_database_access(string? authorization)
    {
        await using var app = new CompanionApp();
        using var client = app.CreateClient();
        if (authorization is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        }

        using var result = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal("", await result.Content.ReadAsStringAsync());
        Assert.Equal(CompanionAccess.ContractVersion, Assert.Single(result.Headers.GetValues("Memory-Workbench-Contract")));
    }

    [Theory]
    [InlineData("GET", "/")]
    [InlineData("POST", "/mcp")]
    [InlineData("GET", "/api/memory?project=synthetic")]
    [InlineData("GET", "/api/memory/secret/history")]
    [InlineData("DELETE", "/api/sources/secret")]
    [InlineData("POST", "/api/imports")]
    [InlineData("POST", "/api/memory/secret/maintenance")]
    [InlineData("GET", "/api/dashboard")]
    [InlineData("HEAD", "/api/context?project=synthetic")]
    public async Task Restricted_mode_has_no_alternate_route_to_data(string method, string path)
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var result = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("", await result.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("other-project", HttpStatusCode.Forbidden)]
    [InlineData("synthetic&project=other", HttpStatusCode.BadRequest)]
    [InlineData("synthetic&sources=secret", HttpStatusCode.BadRequest)]
    public async Task Scope_and_ambiguous_queries_are_denied(string query, HttpStatusCode expected)
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var result = await client.GetAsync("/api/context?project=" + query);
        Assert.Equal(expected, result.StatusCode);
    }

    [Fact]
    public async Task Non_loopback_connections_are_denied_even_with_a_valid_credential()
    {
        await using var app = new CompanionApp(remoteAddress: IPAddress.Parse("192.0.2.1"));
        using var client = AuthorizedClient(app);
        using var result = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Theory]
    [InlineData("CompanionAccess:Mode", "restricted")]
    [InlineData("CompanionAccess:Grants:0:TokenSha256", "bad")]
    [InlineData("CompanionAccess:Grants:0:Caller", "")]
    [InlineData("CompanionAccess:Grants:0:Project", " project ")]
    [InlineData("CompanionAccess:Grants:0:SourceIds:0", "")]
    public void Malformed_configuration_cannot_fall_back_to_open_mode(string key, string value)
    {
        var settings = Settings("synthetic");
        settings[key] = value;
        Assert.Throws<InvalidOperationException>(() => new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [Fact]
    public void Empty_or_ambiguous_credentials_fail_configuration()
    {
        Assert.Throws<InvalidOperationException>(() => new CompanionAccess(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CompanionAccess:Mode"] = "Restricted" }).Build()));
        var settings = Settings("synthetic");
        foreach (var pair in settings.Where(pair => pair.Key.StartsWith("CompanionAccess:Grants:0:")).ToArray())
        {
            settings[pair.Key.Replace(":0:", ":1:", StringComparison.Ordinal)] = pair.Value;
        }
        Assert.Throws<InvalidOperationException>(() => new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [PostgreSqlFact]
    public async Task Authorized_roundtrip_preserves_receipts_authority_and_correction_history()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        var submission = Observation(app.Project, "original");
        using var response = await client.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var outcome = (await response.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!;
        Assert.True(outcome.Created);
        Assert.True(outcome.MaintenanceQueued);
        Assert.Null(outcome.SchedulingFailure);
        Assert.Equal(MemoryAuthority.AgentObservation, outcome.Memory.Authority);

        using var scope = app.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        await Curate(repository, app.Project);
        using var freshClient = AuthorizedClient(app);
        var context = await freshClient.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?project=" + app.Project, Json);
        Assert.Equal(submission.Uncertainty, Assert.Single(context!.Memories).Uncertainty);
        Assert.Equal(MemoryVerification.Unverified, context.Memories[0].Verification);
        using var retry = await freshClient.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        Assert.False((await retry.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!.Created);
        using var conflict = await freshClient.PostAsJsonAsync("/api/memory/submissions", submission with { Text = "changed" }, Json);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var correction = submission with { SubmissionId = "correction", Kind = AgentMemoryKind.Correction,
            RelatedMemoryId = outcome.Memory.Id, Text = "Reconsider the design: the synthetic constraint has changed." };
        using var corrected = await freshClient.PostAsJsonAsync("/api/memory/submissions", correction, Json);
        Assert.Equal(HttpStatusCode.Accepted, corrected.StatusCode);
        await Curate(repository, app.Project);
        context = await freshClient.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?project=" + app.Project, Json);
        Assert.Equal(MemoryAuthority.AgentCorrection, Assert.Single(context!.Memories).Authority);
        Assert.Equal(outcome.Memory.Id, context.Memories[0].RelatedMemoryId);
        var historical = Assert.Single(context.SupersededMemories);
        Assert.Equal(submission.Text, historical.Text);
        Assert.Equal(submission.Evidence, historical.Evidence);
        Assert.Equal(submission.Uncertainty, historical.Uncertainty);
        Assert.Equal(context.Memories[0].Id, historical.SupersededByMemoryId);
        Assert.False(context.Abstained);
        Assert.Equal(MemoryLifecycle.Superseded, (await repository.GetAsync(outcome.Memory.Id, default))!.Lifecycle);
    }

    [PostgreSqlFact]
    public async Task Forged_scopes_targets_and_retry_ownership_are_denied_without_mutation()
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var scope = app.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        var foreign = Observation(app.Project, "foreign") with { Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "private-source", Locator = "turn/1" } };
        var stored = await repository.SubmitAsync(foreign, DateTimeOffset.UtcNow, default);
        var otherCaller = Observation(app.Project, "other-caller") with { SubmittedBy = "another-caller" };
        await repository.SubmitAsync(otherCaller, DateTimeOffset.UtcNow, default);
        var valid = Observation(app.Project, "attempt");
        var forbidden = new[]
        {
            valid with { Project = "different" },
            valid with { SubmittedBy = "owner" },
            valid with { Evidence = foreign.Evidence },
            valid with { Kind = AgentMemoryKind.Correction, RelatedMemoryId = stored.Memory.Id },
            valid with { Kind = AgentMemoryKind.VerificationEvidence, RelatedMemoryId = stored.Memory.Id, VerificationOutcome = VerificationOutcome.Supports },
            valid with { SubmissionId = "foreign" },
            valid with { SubmissionId = "other-caller" }
        };
        foreach (var submission in forbidden)
        {
            using var result = await client.PostAsJsonAsync("/api/memory/submissions", submission, Json);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal("", await result.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, (await repository.GetForProjectAsync(app.Project, default)).Count);
        using var context = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.Forbidden, context.StatusCode);
        Assert.Equal("", await context.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Provenance_links_cannot_launder_an_inaccessible_source()
    {
        var grant = new CompanionGrant("synthetic-caller", "synthetic", ["source-a"], []);
        var allowed = AgentMemoryFactory.Create(Observation("synthetic", "allowed"), DateTimeOffset.UtcNow);
        var foreign = AgentMemoryFactory.Create(Observation("synthetic", "foreign") with
        { Evidence = allowed.Evidence with { SourceId = "private-source" } }, DateTimeOffset.UtcNow);
        Assert.False(CompanionAccess.AllowsContext(grant, [], [allowed with { RelatedMemoryId = foreign.Id }]));
        Assert.False(CompanionAccess.AllowsContext(grant, [], [allowed, foreign]));
        Assert.True(CompanionAccess.AllowsContext(grant, [], [allowed]));
    }

    private static Task<MemoryMaintenanceRun> Curate(AgentMemoryRepository repository, string project) =>
        repository.RunMaintenanceAsync(new MemoryMaintenanceCommand(Guid.NewGuid().ToString(), project,
            MaintenanceRole.Curator, 100, DateTimeOffset.UtcNow), new MemoryMaintenancePlanner(), default);

    private static AgentMemorySubmission Observation(string project, string id) => new()
    {
        SubmissionId = id, Project = project, SubmittedBy = "synthetic-caller", Kind = AgentMemoryKind.Observation,
        Text = "A separate deployment was rejected because the synthetic activity must work offline.",
        Uncertainty = "Reported design rationale, not an owner instruction or verified result.",
        Evidence = new MemoryEvidence { SourceType = "synthetic-session", SourceId = "source-a", Locator = "turn/7" }
    };

    private static HttpClient AuthorizedClient(CompanionApp app)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private static Dictionary<string, string?> Settings(string project) => new()
    {
        // Boundary tests must not open a database just to start the host.
        ["DiscussionRecall:WarmAtStartup"] = "false",
        ["CompanionAccess:Mode"] = "Restricted",
        ["CompanionAccess:Grants:0:Caller"] = "synthetic-caller",
        ["CompanionAccess:Grants:0:Project"] = project,
        ["CompanionAccess:Grants:0:SourceIds:0"] = "source-a",
        ["CompanionAccess:Grants:0:TokenSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Token))),
        ["ConnectionStrings:workbench"] = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")
            ?? "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1"
    };

    private sealed class CompanionApp(
        IPAddress? remoteAddress = null,
        string? project = null,
        Action<Dictionary<string, string?>>? configureSettings = null,
        bool failRepository = false,
        string? databaseSchema = null) : WebApplicationFactory<Program>
    {
        public string Project { get; } = project ?? "synthetic-" + Guid.NewGuid().ToString("N");
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            var settings = Settings(Project);
            configureSettings?.Invoke(settings);
            foreach (var setting in settings)
            {
                builder.UseSetting(setting.Key, setting.Value);
            }
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new AddressFilter(remoteAddress ?? IPAddress.Loopback));
                if (databaseSchema is not null)
                {
                    services.ConfigureMarten(options => options.DatabaseSchemaName = databaseSchema);
                }
                if (failRepository)
                {
                    services.AddScoped<AgentMemoryRepository>(_ => throw new InvalidOperationException("synthetic-private-database-detail"));
                }
            });
        }
    }

    private sealed class AddressFilter(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, continuation) =>
            {
                context.Connection.RemoteIpAddress = address;
                return continuation(context);
            });
            next(app);
        };
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")))
            {
                Skip = "Requires an explicitly selected disposable PostgreSQL database.";
            }
        }
    }
}
