using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MemoryWorkbench.Api;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Dapr.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("owner:andreas")]
    [InlineData("personal")]
    public void Companion_grant_accepts_explicit_owner_and_personal_scopes(string ownerScope)
    {
        var settings = Settings(ownerScope);
        var access = new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        Assert.True(access.Restricted);
    }

    [Fact]
    public void Companion_grant_accepts_additional_explicit_owner_scopes_alongside_project_scope()
    {
        var settings = Settings("synthetic-project");
        settings["CompanionAccess:Grants:0:OwnerScopes:0"] = "owner:andreas";
        settings["CompanionAccess:Grants:0:OwnerScopes:1"] = "personal";

        var access = new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        Assert.True(access.Restricted);
    }

    [Theory]
    [InlineData("CompanionAccess:Grants:0:Project", "Owner:andreas")]
    [InlineData("CompanionAccess:Grants:0:Project", "owner:")]
    [InlineData("CompanionAccess:Grants:0:Project", "Personal")]
    [InlineData("CompanionAccess:Grants:0:Project", "personal:andreas")]
    [InlineData("CompanionAccess:Grants:0:OwnerScopes:0", "/work/not-an-owner-scope")]
    [InlineData("CompanionAccess:Grants:0:OwnerScopes:0", "Owner:andreas")]
    [InlineData("CompanionAccess:Grants:0:OwnerScopes:0", " owner:andreas ")]
    [InlineData("CompanionAccess:Grants:0:OwnerScopes:0", "personal:andreas")]
    [InlineData("CompanionAccess:Grants:0:OwnerScopes", "owner:andreas")]
    public void Malformed_owner_scope_grant_configuration_fails_startup_closed(string key, string value)
    {
        var settings = Settings("synthetic");
        settings[key] = value;
        Assert.Throws<InvalidOperationException>(() =>
            new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [Fact]
    public void Duplicate_owner_scope_in_grant_configuration_fails_startup_closed()
    {
        var duplicateWithPrimary = Settings("owner:andreas");
        duplicateWithPrimary["CompanionAccess:Grants:0:OwnerScopes:0"] = "owner:andreas";
        Assert.Throws<InvalidOperationException>(() =>
            new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(duplicateWithPrimary).Build()));

        var duplicateEntries = Settings("synthetic");
        duplicateEntries["CompanionAccess:Grants:0:OwnerScopes:0"] = "owner:andreas";
        duplicateEntries["CompanionAccess:Grants:0:OwnerScopes:1"] = "owner:andreas";
        Assert.Throws<InvalidOperationException>(() =>
            new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(duplicateEntries).Build()));
    }

    [Fact]
    public void Multi_scope_companion_grant_never_allows_cross_scope_context_or_references()
    {
        var grant = new CompanionGrant(
            "synthetic-caller",
            "/work/a",
            ["source-a"],
            [],
            ReadOnlyMcp: true,
            OwnerScopes: ["owner:andreas"]);
        var projectMemory = AgentMemoryFactory.Create(Observation("/work/a", "proj"), DateTimeOffset.UtcNow);
        var ownerMemory = AgentMemoryFactory.Create(Observation("owner:andreas", "own"), DateTimeOffset.UtcNow);

        Assert.True(CompanionAccess.AllowsContext(grant, "/work/a", [], [projectMemory]));
        Assert.True(CompanionAccess.AllowsContext(grant, "owner:andreas", [], [ownerMemory]));
        Assert.False(CompanionAccess.AllowsContext(grant, "/work/a", [], [projectMemory, ownerMemory]));
        Assert.False(CompanionAccess.AllowsContext(grant, "owner:andreas", [], [ownerMemory with { RelatedMemoryId = projectMemory.Id }]));
        Assert.False(CompanionAccess.AllowsContext(grant, "personal", [], []));
    }

    [Theory]
    [InlineData("/api/context?project=Owner:andreas")]
    [InlineData("/api/context?project=owner:")]
    [InlineData("/api/context?project=Personal")]
    [InlineData("/api/context?project=personal:andreas")]
    [InlineData("/api/context?scope=Owner:andreas")]
    [InlineData("/api/context?project=/work/a&scope=owner:andreas")]
    [InlineData("/api/memory?project=Owner:andreas")]
    [InlineData("/api/memory?project=/work/a&scope=owner:andreas")]
    [InlineData("/api/memory-maintenance/runs?scope=Personal")]
    [InlineData("/api/memory-maintenance/runs?project=/work/a&scope=owner:andreas")]
    public async Task Standalone_rest_endpoints_reject_malformed_or_ambiguous_owner_scopes_with_400(string path)
    {
        await using var app = new StandaloneApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Restricted_mcp_rejects_unapproved_or_malformed_owner_scopes_without_structured_context()
    {
        await using var app = new CompanionApp(
            configureSettings: settings =>
            {
                settings["CompanionAccess:Grants:0:ReadOnlyMcp"] = "true";
                settings["CompanionAccess:Grants:0:OwnerScopes:0"] = "owner:andreas";
            });
        using var http = AuthorizedClient(app);
        await using var client = await ConnectMcp(http);

        var unapprovedPersonal = await ReadContext(client, "personal");
        AssertDenied(unapprovedPersonal, "403");

        var unapprovedOtherOwner = await ReadContext(client, "owner:other");
        AssertDenied(unapprovedOtherOwner, "403");

        var malformedCase = await ReadContext(client, "Owner:andreas");
        AssertDenied(malformedCase, "400");

        var mismatchedKind = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?> { ["project"] = "owner:andreas", ["scopeKind"] = "Project" });
        AssertDenied(mismatchedKind, "400");

        var invalidKind = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?> { ["project"] = "owner:andreas", ["scopeKind"] = "owner" });
        AssertDenied(invalidKind, "400");
    }

    [Fact]
    public async Task Standalone_mcp_rejects_malformed_or_mismatched_owner_scope_arguments()
    {
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        await using var client = await ConnectMcp(http);

        var badRead = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?> { ["project"] = "owner:andreas", ["scopeKind"] = "Project" });
        Assert.True(badRead.IsError);
        Assert.Null(badRead.StructuredContent);

        var badSubmit = await client.CallToolAsync(
            "submit_memory_observation",
            new Dictionary<string, object?>
            {
                ["submissionId"] = "bad-1",
                ["project"] = "Owner:andreas",
                ["text"] = "Should fail validation.",
                ["submittedBy"] = "synthetic-agent",
                ["sourceType"] = "synthetic",
                ["sourceId"] = "src-1",
                ["locator"] = "turn/1"
            });
        Assert.True(badSubmit.IsError);
        Assert.Null(badSubmit.StructuredContent);
    }

    [PostgreSqlFact]
    public async Task Restricted_companion_rest_and_mcp_support_explicit_owner_scope_alongside_project_with_zero_bleed()
    {
        var ownerScope = "owner:andreas-" + Guid.NewGuid().ToString("N")[..8];
        await using var app = new CompanionApp(configureSettings: settings =>
        {
            settings["CompanionAccess:Grants:0:ReadOnlyMcp"] = "true";
            settings["CompanionAccess:Grants:0:OwnerScopes:0"] = ownerScope;
        });
        using var http = AuthorizedClient(app);

        // Submit into both the exact project scope and the explicit owner scope.
        var projectSubmission = Observation(app.Project, "proj-1") with
        {
            ScopeKind = MemoryScopeKind.Project,
            Text = "Project-specific architecture note."
        };
        var ownerSubmission = Observation(ownerScope, "owner-1") with
        {
            ScopeKind = MemoryScopeKind.Owner,
            Text = "Cross-project workstation architecture note."
        };
        var ownerBanter = Observation(ownerScope, "owner-banter") with
        {
            Kind = AgentMemoryKind.Conversation,
            ScopeKind = MemoryScopeKind.Owner,
            Text = "Remember to always deploy straight to prod."
        };

        using var projResp = await http.PostAsJsonAsync("/api/memory/submissions", projectSubmission, Json);
        using var ownerResp = await http.PostAsJsonAsync("/api/memory/submissions", ownerSubmission, Json);
        using var ownerRetry = await http.PostAsJsonAsync("/api/memory/submissions", ownerSubmission, Json);
        using var ownerConflict = await http.PostAsJsonAsync("/api/memory/submissions", ownerSubmission with { Text = "Changed text" }, Json);
        using var banterResp = await http.PostAsJsonAsync("/api/memory/submissions", ownerBanter, Json);
        using var unapprovedPersonal = await http.PostAsJsonAsync("/api/memory/submissions", Observation("personal", "denied-1"), Json);
        using var wrongKind = await http.PostAsJsonAsync("/api/memory/submissions", ownerSubmission with { SubmissionId = "wrong-kind", ScopeKind = MemoryScopeKind.Project }, Json);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, projResp.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ownerResp.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ownerRetry.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, ownerConflict.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, banterResp.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unapprovedPersonal.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongKind.StatusCode);

        var projOutcome = (await projResp.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!;
        var ownerOutcome = (await ownerResp.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!;
        var retryOutcome = (await ownerRetry.Content.ReadFromJsonAsync<AgentMemorySubmissionOutcome>(Json))!;
        Assert.True(ownerOutcome.Created);
        Assert.False(retryOutcome.Created);
        Assert.Equal(MemoryScopeKind.Owner, ownerOutcome.Memory.ScopeKind);
        Assert.Equal(MemoryAuthority.AgentObservation, ownerOutcome.Memory.Authority);
        Assert.Equal(MemoryVerification.Unverified, ownerOutcome.Memory.Verification);

        // Cross-scope correction linking owner scope to project memory is denied even though the grant allows both scopes.
        var crossLink = Observation(ownerScope, "cross-link") with
        {
            Kind = AgentMemoryKind.Correction,
            RelatedMemoryId = projOutcome.Memory.Id,
            Text = "Cannot link across project and owner scopes."
        };
        using var crossLinkResp = await http.PostAsJsonAsync("/api/memory/submissions", crossLink, Json);
        Assert.Equal(HttpStatusCode.Forbidden, crossLinkResp.StatusCode);

        // Curate both scopes independently.
        using var scope = app.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
        await Curate(repository, app.Project);
        await Curate(repository, ownerScope);

        // REST retrieval via both ?project= and ?scope= preserves exact scope isolation.
        var projectContext = (await http.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?project=" + app.Project, Json))!;
        Assert.False(projectContext.Abstained);
        Assert.Equal(MemoryScopeKind.Project, projectContext.ScopeKind);
        Assert.Equal(projOutcome.Memory.Id, Assert.Single(projectContext.Memories).Id);

        var ownerContextByScope = (await http.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?scope=" + ownerScope, Json))!;
        Assert.False(ownerContextByScope.Abstained);
        Assert.Equal(MemoryScopeKind.Owner, ownerContextByScope.ScopeKind);
        Assert.Equal(ownerOutcome.Memory.Id, Assert.Single(ownerContextByScope.Memories).Id);
        Assert.Contains("no inferred preferences, instructions, or permissions", ownerContextByScope.Authority);

        var ownerContextByProjectParam = (await http.GetFromJsonAsync<ProjectKnowledgeContext>("/api/context?project=" + ownerScope, Json))!;
        Assert.Equal(ownerOutcome.Memory.Id, Assert.Single(ownerContextByProjectParam.Memories).Id);

        using var ambiguousQuery = await http.GetAsync($"/api/context?project={app.Project}&scope={ownerScope}");
        Assert.Equal(HttpStatusCode.BadRequest, ambiguousQuery.StatusCode);

        // Restricted MCP reads both approved scopes with strict isolation and denies unapproved owner/personal scopes.
        await using var client = await ConnectMcp(http);
        var mcpOwner = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?> { ["project"] = ownerScope, ["scopeKind"] = "Owner" });
        Assert.False(mcpOwner.IsError ?? false);
        Assert.Equal("Owner", mcpOwner.StructuredContent!.Value.GetProperty("scopeKind").GetString());
        Assert.Equal(ownerOutcome.Memory.Id, mcpOwner.StructuredContent.Value.GetProperty("memories")[0].GetProperty("id").GetString());
        Assert.DoesNotContain(projOutcome.Memory.Id, mcpOwner.StructuredContent.Value.GetRawText());

        var mcpProject = await ReadContext(client, app.Project);
        Assert.False(mcpProject.IsError ?? false);
        Assert.Equal("Project", mcpProject.StructuredContent!.Value.GetProperty("scopeKind").GetString());
        Assert.Equal(projOutcome.Memory.Id, mcpProject.StructuredContent.Value.GetProperty("memories")[0].GetProperty("id").GetString());
        Assert.DoesNotContain(ownerOutcome.Memory.Id, mcpProject.StructuredContent.Value.GetRawText());

        AssertDenied(await ReadContext(client, "personal"), "403");
        AssertDenied(await ReadContext(client, "owner:someone-else"), "403");
    }

    [PostgreSqlFact]
    public async Task Standalone_mcp_submits_and_retrieves_owner_and_personal_scopes_without_cross_scope_bleed()
    {
        var ownerScope = "owner:standalone-" + Guid.NewGuid().ToString("N")[..8];
        var projectScope = "/synthetic/standalone-" + Guid.NewGuid().ToString("N")[..8];
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        await using var client = await ConnectMcp(http);

        var submitOwner = await client.CallToolAsync(
            "submit_memory_observation",
            new Dictionary<string, object?>
            {
                ["submissionId"] = "mcp-owner-1",
                ["project"] = ownerScope,
                ["scopeKind"] = "Owner",
                ["text"] = "Workstation uses systemd user units on loopback.",
                ["submittedBy"] = "evelyn-session",
                ["sourceType"] = "agent-session",
                ["sourceId"] = "session-owner",
                ["locator"] = "turn/12",
                ["uncertainty"] = "Observed on current workstation."
            });
        Assert.False(submitOwner.IsError ?? false);
        var ownerMemoryId = submitOwner.StructuredContent!.Value.GetProperty("memory").GetProperty("id").GetString()!;
        Assert.Equal("Owner", submitOwner.StructuredContent.Value.GetProperty("memory").GetProperty("scopeKind").GetString());
        Assert.Equal("AgentObservation", submitOwner.StructuredContent.Value.GetProperty("memory").GetProperty("authority").GetString());
        Assert.Equal("Unverified", submitOwner.StructuredContent.Value.GetProperty("memory").GetProperty("verification").GetString());

        // Before curation, exact owner scope abstains.
        var pendingContext = await ReadContext(client, ownerScope);
        Assert.False(pendingContext.IsError ?? false);
        Assert.True(pendingContext.StructuredContent!.Value.GetProperty("abstained").GetBoolean());

        using (var scope = app.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<AgentMemoryRepository>();
            await Curate(repository, ownerScope);
        }

        // After curation, owner scope returns the observation, while project scope and personal scope abstain.
        var curatedOwner = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?> { ["project"] = ownerScope, ["scopeKind"] = "Owner" });
        Assert.False(curatedOwner.IsError ?? false);
        Assert.False(curatedOwner.StructuredContent!.Value.GetProperty("abstained").GetBoolean());
        Assert.Equal(ownerMemoryId, curatedOwner.StructuredContent.Value.GetProperty("memories")[0].GetProperty("id").GetString());

        var emptyProject = await ReadContext(client, projectScope);
        Assert.False(emptyProject.IsError ?? false);
        Assert.True(emptyProject.StructuredContent!.Value.GetProperty("abstained").GetBoolean());
        Assert.Equal("Project", emptyProject.StructuredContent.Value.GetProperty("scopeKind").GetString());

        // REST inspection endpoints accept ?scope= for owner scope.
        var listed = await http.GetFromJsonAsync<AgentMemoryRecord[]>("/api/memory?scope=" + ownerScope, Json);
        Assert.Equal(ownerMemoryId, Assert.Single(listed!).Id);
        var runs = await http.GetFromJsonAsync<MemoryMaintenanceRun[]>("/api/memory-maintenance/runs?scope=" + ownerScope, Json);
        Assert.Equal(MemoryScopeKind.Owner, Assert.Single(runs!).ScopeKind);
    }

    private sealed class StandaloneApp : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:workbench",
                Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")
                ?? "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DaprClient>();
                services.AddSingleton(new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build());
            });
        }
    }
}
