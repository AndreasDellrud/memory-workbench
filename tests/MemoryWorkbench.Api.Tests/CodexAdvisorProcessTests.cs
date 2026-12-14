using System.Text.Json;
using MemoryWorkbench.Api.Jobs;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class CodexAdvisorProcessTests
{
    [Theory]
    [InlineData("codex", null, "auth.json", true, "gpt-6-luna")]
    [InlineData("codex", null, "auth.json", false, "gpt-6.2-sol")]
    [InlineData("codex", "pinned", "auth.json", true, "pinned")]
    [InlineData("codex", null, null, true, null)]
    [InlineData("claude", null, "auth.json", true, null)]
    public void SubscriptionDefaultDependsOnWorkload(string provider, string? model, string? auth, bool tags, string? expected) =>
        Assert.Equal(expected, CodexAdvisorProcess.EffectiveModel(provider, model, auth, tags));

    [Fact]
    public void IsolatesCodexAndSkipsRepoCheckWithoutRecordingTrust()
    {
        var info = VerificationProcess.Create("/usr/bin/codex", "/isolated");
        info.Environment["OPENAI_API_KEY"] = "synthetic";
        info.Environment["CODEX_API_KEY"] = "synthetic";
        info.Environment["CODEX_HOME"] = "/untrusted";
        info.Environment["OPENAI_BASE_URL"] = "https://example.invalid";
        CodexAdvisorProcess.Configure(info, "test-model", null);

        Assert.All(info.Environment, entry => Assert.Equal(entry.Key == "PATH" ? "/usr/bin:/bin" : "/isolated", entry.Value));
        Assert.Equal("/isolated", info.Environment["CODEX_HOME"]);
        var args = info.ArgumentList;
        Assert.Contains("--skip-git-repo-check", args);
        Assert.DoesNotContain("--trust", args);
        Assert.Contains("--ignore-user-config", args);
        Assert.Contains("--ignore-rules", args);
        Assert.Contains("approval_policy=never", args);
        Assert.Contains("forced_login_method=chatgpt", args);
        Assert.Contains("tools.experimental_request_user_input.enabled=false", args);
        Assert.Contains("web_search=\"disabled\"", args);
        Assert.Equal("-", args[^1]);
        foreach (var feature in new[] { "apps", "hooks", "plugins", "shell_tool", "unified_exec", "multi_agent",
            "image_generation", "view_image", "browser_use", "computer_use", "goals", "sleep_tool" })
            Assert.Equal("--disable", args[args.IndexOf(feature) - 1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("test-model")]
    public void SubscriptionMountIsReadOnlyAndRestrictedToSystemCodex(string? model)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var auth = Path.Combine(directory.FullName, "auth.json");
            File.WriteAllText(auth, "synthetic");
            var info = VerificationProcess.Create("/usr/bin/codex", directory.FullName);
            Assert.Throws<InvalidOperationException>(() => CodexAdvisorProcess.Configure(info, null, "auth.json"));
            Assert.Throws<InvalidOperationException>(() => CodexAdvisorProcess.Configure(
                VerificationProcess.Create("/tmp/other", directory.FullName), null, auth));

            foreach (var mode in new[] { UnixFileMode.None, UnixFileMode.UserWrite, UnixFileMode.UserRead | UnixFileMode.GroupRead })
            {
                File.SetUnixFileMode(auth, mode);
                Assert.Throws<InvalidOperationException>(() => CodexAdvisorProcess.Configure(info, model, auth));
            }
            File.SetUnixFileMode(auth, model is null ? UnixFileMode.UserRead : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            CodexAdvisorProcess.Configure(info, model, auth);
            Assert.Equal("/usr/bin/bwrap", info.FileName);
            Assert.Equal("/work", info.Environment["HOME"]);
            Assert.Equal("/codex", info.Environment["CODEX_HOME"]);
            Assert.Equal("disabled:", info.Environment["CODEX_REFRESH_TOKEN_URL_OVERRIDE"]);
            Assert.Equal("disabled:", info.Environment["CODEX_REVOKE_TOKEN_URL_OVERRIDE"]);
            var args = info.ArgumentList;
            Assert.Equal("--ro-bind", args[args.IndexOf(auth) - 1]);
            Assert.Equal("/codex/auth.json", args[args.IndexOf(auth) + 1]);
            var catalog = Path.Combine(directory.FullName, "models.json");
            Assert.Equal("--ro-bind", args[args.IndexOf(catalog) - 1]);
            Assert.Equal("/codex/models.json", args[args.IndexOf(catalog) + 1]);
            Assert.Contains("model_catalog_json=\"/codex/models.json\"", args);
            using var document = JsonDocument.Parse(File.ReadAllText(catalog));
            var entry = Assert.Single(document.RootElement.GetProperty("models").EnumerateArray());
            var slug = entry.GetProperty("slug").GetString();
            Assert.Equal(model ?? "gpt-6.2-sol", slug);
            Assert.Contains($"--model={slug}", args);
            Assert.Equal("disabled", entry.GetProperty("shell_type").GetString());
            Assert.Empty(entry.GetProperty("experimental_supported_tools").EnumerateArray());
            Assert.False(entry.TryGetProperty("tool_mode", out _));
            Assert.DoesNotContain(directory.FullName, args);
            Assert.DoesNotContain("synthetic", args);
            Assert.Equal("/usr/bin/codex", args[args.IndexOf("--") + 1]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
