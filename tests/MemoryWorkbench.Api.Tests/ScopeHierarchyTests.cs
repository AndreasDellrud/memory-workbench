using System.Net;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("child", "child")]
    [InlineData("child", "parent", "parent", "grand", "grand", "child")]
    [InlineData("child", "parent", "child", "other")]
    [InlineData("child", "personal")]
    [InlineData("owner:example", "parent")]
    [InlineData("child", " parent")]
    [InlineData("child", "")]
    public void Hierarchy_rejects_invalid_links(params string[] pairs) =>
        Assert.Throws<InvalidOperationException>(() => BuildHierarchy(pairs));

    [Fact]
    public void Hierarchy_is_ordinal_and_bounded_at_startup()
    {
        var links = Enumerable.Range(0, ScopeHierarchy.MaximumDepth)
            .SelectMany(index => new[] { $"S{index}", $"S{index + 1}" }).ToArray();
        var hierarchy = BuildHierarchy(links);
        Assert.Equal(links.Where((_, index) => index % 2 == 1), hierarchy.Ancestors("S0"));
        Assert.Empty(hierarchy.Ancestors("s0"));
        Assert.Throws<InvalidOperationException>(() => BuildHierarchy(["extra", "S0", .. links]));
    }

    private static ScopeHierarchy BuildHierarchy(string[] pairs)
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < pairs.Length; i += 2)
        {
            settings[$"ScopeHierarchy:{i / 2}:Child"] = pairs[i];
            settings[$"ScopeHierarchy:{i / 2}:Parent"] = pairs[i + 1];
        }
        return new ScopeHierarchy(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Theory]
    [InlineData("child", "source")]
    [InlineData("personal", "source")]
    [InlineData("parent", null)]
    [InlineData("parent", " source")]
    public void Inherited_grants_require_a_separate_project_and_explicit_sources(string project, string? source)
    {
        var settings = Settings("child");
        const string prefix = "CompanionAccess:Grants:0:InheritedProjects:0";
        settings[prefix + ":Project"] = project;
        settings[prefix + ":SourceIds:0"] = source;
        Assert.Throws<InvalidOperationException>(() =>
            new CompanionAccess(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("true&includeAncestors=false")]
    public async Task Hierarchy_requires_an_explicit_boolean(string flag)
    {
        await using var app = new CompanionApp();
        using var client = AuthorizedClient(app);
        using var response = await client.GetAsync($"/api/context?scope={app.Project}&includeAncestors={flag}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
