using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Marten;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData(false, 1_000_000, 65_536)]
    [InlineData(false, 1_024, 1_024)]
    [InlineData(true, 1_024, 1_024)]
    public async Task Server_body_limit_is_set_before_reading_and_preserves_stricter_server_limits(
        bool readOnly, long original, long expected)
    {
        var access = new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(Settings("synthetic")).Build());
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Method = "POST";
        context.Request.Path = "/api/memory/submissions";
        context.Request.Headers.Authorization = "Bearer " + Token;
        var feature = new BodyLimitFeature(readOnly, original);
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
        var reachedHandler = false;
        await access.InvokeAsync(context, next =>
        {
            Assert.Null(next.Request.ContentLength);
            Assert.Equal(expected, feature.MaxRequestBodySize);
            reachedHandler = true;
            return Task.CompletedTask;
        });
        Assert.True(reachedHandler);
    }

    [Theory]
    [InlineData("\"project\":\"foreign\",", false)]
    [InlineData("\"Project\":\"foreign\",", false)]
    [InlineData("\"submittedBy\":\"owner\",", false)]
    [InlineData("\"sourceId\":\"private-source\",", true)]
    [InlineData("\"SourceId\":\"private-source\",", true)]
    public async Task Duplicate_JSON_properties_are_rejected_before_any_database_access(string duplicate, bool nested)
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        var json = JsonSerializer.Serialize(Observation(app.Project, "ambiguous"), Json);
        json = nested ? json.Replace("\"evidence\":{", "\"evidence\":{" + duplicate, StringComparison.Ordinal)
            : "{" + duplicate + json[1..];
        using var response = await client.PostAsync("/api/memory/submissions", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Malformed_JSON_and_unexpected_errors_do_not_expose_credentials_in_Development()
    {
        await using var app = new CompanionApp(failRepository: true);
        using var client = AuthorizedClient(app);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/plain");
        using var malformed = await client.PostAsync("/api/memory/submissions", new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("", await malformed.Content.ReadAsStringAsync());

        using var failure = await client.GetAsync("/api/context?project=" + app.Project);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        var body = await failure.Content.ReadAsStringAsync();
        Assert.Equal("{\"error\":\"Companion request failed.\"}", body);
        Assert.DoesNotContain(Token, body);
        Assert.DoesNotContain("synthetic-private-database-detail", body);
        Assert.True(failure.Headers.CacheControl!.NoStore);
    }

    [Theory]
    [InlineData("CompanionAccess:Mode", "misspelled")]
    [InlineData("CompanionAccess:Grants:0:TokenSha256", "synthetic-secret-invalid-digest")]
    public async Task Invalid_configuration_prevents_the_HTTP_host_from_starting(string key, string value)
    {
        await using var app = new CompanionApp(configureSettings: settings => settings[key] = value);
        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());
        Assert.DoesNotContain(Token, exception.ToString());
        Assert.DoesNotContain("synthetic-secret-invalid-digest", exception.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Restricted_request_body_limit_is_applied_before_binding(int excessBytes)
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        // A JSON string is invalid for submission, but exactly-at-limit reaches binding (400).
        var body = "\"" + new string('x', (int)CompanionAccess.MaximumRequestBytes - 2 + excessBytes) + "\"";
        using var result = await client.PostAsync("/api/memory/submissions", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(excessBytes == 0 ? HttpStatusCode.BadRequest : HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
        Assert.Equal("", await result.Content.ReadAsStringAsync());
    }

    [PostgreSqlFact]
    public async Task Narrowing_and_revoking_grants_on_restart_apply_to_existing_records_and_retries()
    {
        await using var original = new CompanionApp(configureSettings: settings =>
            settings["CompanionAccess:Grants:0:SourceIds:1"] = "source-b");
        using var originalClient = AuthorizedClient(original);
        var submission = Observation(original.Project, "retained");
        using var stored = await originalClient.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stored.StatusCode);
        var sourceB = submission with
        {
            SubmissionId = "retained-b",
            Evidence = submission.Evidence with { SourceId = "source-b" }
        };
        using var storedB = await originalClient.PostAsJsonAsync("/api/memory/submissions", sourceB, Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, storedB.StatusCode);
        using var originalContext = await originalClient.GetAsync("/api/context?project=" + original.Project);
        Assert.Equal(HttpStatusCode.OK, originalContext.StatusCode);

        await using var narrowed = new CompanionApp(project: original.Project);
        using var narrowedClient = AuthorizedClient(narrowed);
        using var context = await narrowedClient.GetAsync("/api/context?project=" + original.Project);
        using var retry = await narrowedClient.PostAsJsonAsync("/api/memory/submissions", sourceB, Json);
        Assert.Equal(HttpStatusCode.Forbidden, context.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
        Assert.Equal("", await context.Content.ReadAsStringAsync());
        Assert.Equal("", await retry.Content.ReadAsStringAsync());
        using var stillAllowed = await narrowedClient.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stillAllowed.StatusCode);

        await using var revoked = new CompanionApp(project: original.Project,
            configureSettings: settings => settings["CompanionAccess:Grants:0:TokenSha256"] = new string('f', 64));
        using var revokedClient = AuthorizedClient(revoked);
        using var revokedContext = await revokedClient.GetAsync("/api/context?project=" + original.Project);
        using var revokedRetry = await revokedClient.PostAsJsonAsync("/api/memory/submissions", submission, Json);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedContext.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedRetry.StatusCode);
        Assert.Equal("", await revokedContext.Content.ReadAsStringAsync());
        using var scope = original.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        Assert.Equal(2, (await repository.GetForProjectAsync(original.Project, default)).Count);
    }

    [PostgreSqlTheory]
    [InlineData("related", false)]
    [InlineData("duplicate", false)]
    [InlineData("superseded", false)]
    [InlineData("related", true)]
    [InlineData("duplicate", true)]
    [InlineData("superseded", true)]
    public async Task Missing_or_inaccessible_provenance_links_deny_context_and_submission(string link, bool inaccessible)
    {
        await using var app = new CompanionApp();
        using var scope = app.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        var stored = await repository.SubmitAsync(Observation(app.Project, "original"), DateTimeOffset.UtcNow, default);
        var targetId = "missing-private-record";
        if (inaccessible)
        {
            var foreign = await repository.SubmitAsync(Observation(app.Project, "foreign") with
            { Evidence = stored.Memory.Evidence with { SourceId = "private-source" } }, DateTimeOffset.UtcNow, default);
            targetId = foreign.Memory.Id;
        }
        var linked = link switch
        {
            "related" => stored.Memory with { RelatedMemoryId = targetId },
            "duplicate" => stored.Memory with { DuplicateOfMemoryId = targetId },
            _ => stored.Memory with { SupersededByMemoryId = targetId }
        };
        await using (var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            _ = await session.LoadAsync<AgentMemoryRecord>(linked.Id);
            session.Store(linked);
            await session.SaveChangesAsync();
        }
        using var client = AuthorizedClient(app);
        using var context = await client.GetAsync("/api/context?project=" + app.Project);
        using var correction = await client.PostAsJsonAsync("/api/memory/submissions", Observation(app.Project, "correction") with
        { Kind = AgentMemoryKind.Correction, RelatedMemoryId = stored.Memory.Id }, Json);
        using var retry = await client.PostAsJsonAsync("/api/memory/submissions", Observation(app.Project, "original"), Json);
        Assert.Equal(HttpStatusCode.Forbidden, context.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, correction.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
        Assert.Equal("", await context.Content.ReadAsStringAsync());
        Assert.Equal(inaccessible ? 2 : 1, (await repository.GetForProjectAsync(app.Project, default)).Count);
    }

    private sealed class PostgreSqlTheoryAttribute : TheoryAttribute
    {
        public PostgreSqlTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")))
            {
                Skip = "Requires an explicitly selected disposable PostgreSQL database.";
            }
        }
    }

    private sealed class BodyLimitFeature(bool readOnly, long maximum) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => readOnly;
        public long? MaxRequestBodySize { get; set; } = maximum;
    }
}
