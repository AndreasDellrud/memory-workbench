using System.Diagnostics;
using System.Text.Json;
using MemoryWorkbench.Caller;
using Xunit;
using ProjectCaller = MemoryWorkbench.Caller.Caller;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Theory]
    [InlineData("https://user:fixture@GIT.example/Org/App.git/", "git.example/Org/App")]
    [InlineData("git@git.example:Org/App", "git.example/Org/App")]
    [InlineData("ssh://git@git.example:22/Org/App.git", "git.example/Org/App")]
    [InlineData("https://fork.example/Org/App", "fork.example/Org/App")]
    [InlineData("git@git.example:Fork/App.git", "git.example/Fork/App")]
    [InlineData("git@git.example:org/sub/App.git", "git.example/org/sub/App")]
    public void Caller_normalizes_transport_only(string url, string expected) =>
        Assert.Equal(expected, ProjectMap.Identity(url));

    [Theory]
    [InlineData("C:/Org/App")]
    [InlineData("https://git.example/Org/../App")]
    [InlineData("ssh://git.example:2222/Org/App")]
    [InlineData("https://git.example/Org/App?fixture")]
    [InlineData("https://git.example/Org/App%2Frepo")]
    public void Caller_rejects_unsupported_identity(string url) =>
        Assert.Throws<InvalidDataException>(() => ProjectMap.Identity(url));

    [Fact]
    public async Task Caller_stops_before_transport_and_redacts_git_and_mapping_failures()
    {
        using var repo = new ScratchGit();
        using var handler = new UnexpectedTransport();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var error = new StringWriter();
        async Task Reject(string? scope = null)
        {
            Assert.Equal(2, await ProjectCaller.RunAsync(http, repo.Projects(), scope,
                "read", TextReader.Null, TextWriter.Null, error));
            Assert.Contains("exact project key", error.ToString());
            Assert.DoesNotContain("fixture", error.ToString());
            Assert.False(handler.Contacted);
        }

        await Reject();
        foreach (var invalid in new[] { "fixture", "{}", """{"git.example/Org/App":"personal"}""",
            """{"git.example/Org/App":"one","git.example/Org/App":"two"}""",
            """{"git.example/Org/App":" valid"}""", """{"git.example/Org/App":"valid","bad":42}""" })
        {
            File.WriteAllText(repo.Map, invalid);
            await Reject();
        }
        repo.SetMap("Exact");
        Assert.Equal("Exact", repo.Projects().Resolve(""));
        repo.SetMap("Renamed");
        Assert.Equal("Renamed", repo.Projects().Resolve(null));
        await Reject("owner:fixture");
        await Reject(" ");
        repo.Git(repo.Clone, "remote", "add", "upstream", "git@git.example:Org/Other.git");
        await Reject();
        Assert.Equal("Override", repo.Projects().Resolve("Override"));
        repo.Git(repo.Clone, "remote", "remove", "upstream");
        repo.Git(repo.Clone, "remote", "set-url", "--add", "origin", "git@git.example:Org/Other.git");
        await Reject();
        repo.Git(repo.Clone, "remote", "remove", "origin");
        await Reject();
        repo.Git(repo.Clone, "remote", "add", "origin", "https://fixture@git.example/Org/App?fixture");
        await Reject();
        Assert.Equal("Key/Å", new ProjectMap("missing", "missing").Resolve("Key/Å"));
    }

    [Fact]
    public void Caller_respects_configured_url_rewrites_and_ignores_foreign_git_directory()
    {
        using var repo = new ScratchGit();
        File.WriteAllText(repo.Map, """
            {"git.example/Org/App":"Original","mirror.example/Org/App":"Rewritten"}
            """);
        repo.Git(repo.Clone, "remote", "set-url", "origin", "https://git.example/Org/App.git");
        repo.Environment["GIT_DIR"] = Path.Combine(repo.Root, "seed");
        Assert.Equal("Original", repo.Projects().Resolve(null));
        File.WriteAllText(repo.Environment["GIT_CONFIG_GLOBAL"], """
            [url "https://mirror.example/"]
                insteadOf = https://git.example/
            """);
        Assert.Equal("Rewritten", repo.Projects().Resolve(null));
        var suffix = OperatingSystem.IsWindows() ? "\r\r" : "\r";
        repo.Git(repo.Clone, "remote", "set-url", "origin", "https://git.example/Org/App.git" + suffix);
        Assert.Throws<InvalidDataException>(() => repo.Projects().Resolve(null));
    }

    [PostgreSqlFact]
    public async Task Caller_routes_clones_and_linked_worktree_to_exact_restricted_context()
    {
        using var repo = new ScratchGit();
        await using var app = McpApp();
        using var http = AuthorizedClient(app);
        repo.SetMap(app.Project);
        repo.Git(repo.Root, "clone", "seed", "second");
        var second = Path.Combine(repo.Root, "second");
        repo.Git(second, "remote", "set-url", "origin", "git@git.example:Org/App.git");
        repo.Git(second, "worktree", "add", "--orphan", "-b", "linked", "../linked");
        foreach (var path in new[] { repo.Clone, second, Path.Combine(repo.Root, "linked") })
        {
            using var output = new StringWriter();
            Assert.Equal(0, await ProjectCaller.RunAsync(http, repo.Projects(path), "", "read",
                TextReader.Null, output, TextWriter.Null));
            var context = JsonSerializer.Deserialize<JsonElement>(output.ToString());
            Assert.Equal(app.Project, context.GetProperty("project").GetString());
            Assert.Equal("Project", context.GetProperty("scopeKind").GetString());
        }
        Assert.Equal(1, await ProjectCaller.RunAsync(http, repo.Projects(), "Denied", "read",
            TextReader.Null, TextWriter.Null, TextWriter.Null));
    }

    [PostgreSqlFact]
    public async Task Caller_submits_exact_mapped_and_overridden_projects_only()
    {
        using var repo = new ScratchGit();
        await using var app = new StandaloneApp();
        using var http = app.CreateClient();
        var key = "Å/Case Sensitive." + Guid.NewGuid().ToString("N");
        repo.SetMap(key);
        const string observation = """
            {"submissionId":"check-1","text":"Synthetic validation passed.","submittedBy":"fixture",
             "sourceType":"test-run","sourceId":"case-1","locator":"line/1","tags":["check"]}
            """;
        foreach (var scope in new[] { null, key + ".Override" })
        {
            using var output = new StringWriter();
            Assert.Equal(0, await ProjectCaller.RunAsync(http, repo.Projects(), scope, "standalone-submit",
                new StringReader(observation), output, TextWriter.Null));
            var memory = JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("memory");
            Assert.Equal(scope ?? key, memory.GetProperty("project").GetString());
            Assert.Equal("Project", memory.GetProperty("scopeKind").GetString());
            Assert.Equal("Pending", memory.GetProperty("lifecycle").GetString());
        }
        Assert.Equal(1, await ProjectCaller.RunAsync(http, repo.Projects(), null, "standalone-submit",
            new StringReader("""{"Project":"other"}"""), TextWriter.Null, TextWriter.Null));
    }

    private sealed class UnexpectedTransport : HttpMessageHandler
    {
        public bool Contacted { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Contacted = true;
            throw new InvalidOperationException();
        }
    }

    private sealed class ScratchGit : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mwb caller ").FullName;
        public string Clone => Path.Combine(Root, "first");
        public string Map => Path.Combine(Root, "projects.json");

        public Dictionary<string, string> Environment { get; } = new();
        public ProjectMap Projects(string? path = null) => new(path ?? Clone, Map, Environment);

        public ScratchGit()
        {
            Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "global");
            Environment["GIT_CONFIG_COUNT"] = "0";
            Git(Root, "init", "--bare", "seed");
            Git(Root, "clone", "seed", "first");
            Git(Clone, "remote", "set-url", "origin", "https://user:fixture@git.example/Org/App.git");
        }

        public void SetMap(string key) => File.WriteAllText(Map,
            JsonSerializer.Serialize(new Dictionary<string, string> { ["git.example/Org/App"] = key }));

        public void Git(string directory, params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "empty");
            foreach (var argument in args)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
