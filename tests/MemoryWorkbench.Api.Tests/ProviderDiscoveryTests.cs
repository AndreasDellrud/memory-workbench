using System.Text.Json;
using Marten;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [Fact]
    public void ProviderDiscovery_windows_resolution_ignores_relative_entries_and_shell_shims()
    {
        var root = Directory.CreateTempSubdirectory("mwb-path-");
        try
        {
            var executable = Path.Combine(root.FullName, "copilot.exe");
            File.WriteAllText(Path.Combine(root.FullName, "copilot.cmd"), "");
            var path = $".;relative;\"{root.FullName}\"";
            var info = new System.Diagnostics.ProcessStartInfo(executable);
            info.ArgumentList.Add(new string('"', 16500));
            Assert.False(ProviderRuntime.FitsWindowsCommandLine(info));
            Assert.Empty(WindowsExecutable.Find("copilot", path));
            File.WriteAllText(executable, "");
            Assert.Equal(executable, WindowsExecutable.Find("copilot", path));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task ProviderDiscovery_sdk_uses_only_selected_stdio_runtime_and_filters_models()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new RepositoryVerifierTests.RepositoryFixture();
        var mode = Path.Combine(fixture.Root, "mode");
        var executable = fixture.WriteCli($$"""
            exec /usr/bin/python3 -c '
            import json, os, sys, time
            assert "--stdio" in sys.argv and "--headless" in sys.argv
            assert "--no-auto-update" in sys.argv and "--sync-session=off" in sys.argv
            assert os.environ["COPILOT_DISABLE_KEYTAR"] == "1"
            assert os.getcwd() == os.environ["COPILOT_HOME"] == os.environ["HOME"]
            assert "COPILOT_PROVIDERS_CONFIG" not in os.environ
            mode = open("{{mode}}").read()
            if mode=="hang": time.sleep(20)
            while True:
                stream = sys.stdin.buffer
                line = stream.readline()
                if not line: break
                size = int(line.split(b":")[1])
                stream.readline()
                request = json.loads(stream.read(size))
                method = request["method"]
                if method == "connect": result = dict(protocolVersion=3 if mode=="old" else 4)
                elif method == "auth.getStatus": result = dict(isAuthenticated=mode!="out",login="private-login")
                elif method == "models.list":
                    assert mode!="out"
                    result = dict(models=[dict(id="gpt-13.2"),dict(id="gpt-13.2"),
                        dict(id="future-public"),dict(id="private-name"),dict(id="gpt-9-private"),dict(id="local/gpt-9"),
                        dict(id="gpt-8",policy=dict(state="disabled")),dict(id="gpt-7",utility=True)])
                else: raise Exception()
                response = json.dumps(dict(id=request["id"],jsonrpc="2.0",result=result))
                print(f"Content-Length: {len(response)}\r\n\r\n{response}",end="",flush=True)
            ' "$@"
            """);
        File.WriteAllText(mode, "in");
        Assert.Equal(["gpt-13.2"], (await CopilotDiscovery.DiscoverAsync(executable, default)).Models);
        Assert.Equal(["future-public", "gpt-13.2"],
            (await CopilotDiscovery.DiscoverAsync(executable, default, ["future-public", "removed"])).Models);
        File.WriteAllText(mode, "out");
        Assert.Equal(ModelCatalog.SignedOut, await CopilotDiscovery.DiscoverAsync(executable, default));
        File.WriteAllText(mode, "old");
        Assert.Equal(ModelCatalog.Unsupported, await CopilotDiscovery.DiscoverAsync(executable, default));
        File.WriteAllText(mode, "hang");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CopilotDiscovery.DiscoverAsync(executable, cancel.Token).WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task ProviderDiscovery_accepts_slow_but_bounded_copilot_startup()
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "CuratorFixture.exe" : "CuratorFixture");
        Assert.True(File.Exists(executable), executable);
        DirectoryInfo? launcher = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                launcher = Directory.CreateTempSubdirectory("mwb-discovery-fixture-");
                var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                var host = Path.GetFullPath(Path.Combine(runtime, "../../..", "dotnet"));
                static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
                var script = $"#!/bin/sh\nexec {Quote(host)} {Quote(executable + ".dll")} \"$@\"\n";
                executable = Path.Combine(launcher.FullName, "fixture");
                File.WriteAllText(executable, script);
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            var catalog = await CopilotDiscovery.DiscoverAsync(executable, default);
            Assert.Equal(["gpt-13.2"], catalog.Models);
        }
        finally
        {
            launcher?.Delete(recursive: true);
        }
    }

    [PostgreSqlFact]
    public async Task ProviderDiscovery_revalidates_both_slots_without_probing_disallowed_runtimes()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            await using var standalone = new StandaloneApp();
            await using var app = WithProviderSettings(standalone, connectionString);
            var store = app.Services.GetRequiredService<IDocumentStore>();
            foreach (var role in new[] { "curator", "verifier" })
            {
                var section = role == "curator" ? "SemanticCurator" : "Verifier";
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"{section}:Enabled"] = "true",
                    [$"{section}:Provider"] = "agy",
                    [$"{section}:AllowedProviders"] = "agy,copilot",
                    [$"{section}:Executable"] = Environment.ProcessPath,
                    [$"{section}:ScopeRepositories:example"] = "/synthetic"
                }).Build();
                var probes = 0;
                var catalog = new ModelCatalog(["gpt-13.2"], "Discovered");
                var settings = new ProviderSettings(store, configuration, NullLogger<CliSemanticCuratorAdvisor>.Instance)
                {
                    DefaultExecutable = id =>
                    {
                        Assert.Equal("copilot", id);
                        return Environment.ProcessPath!;
                    },
                    Discover = (provider, path, _) =>
                    {
                        Assert.Equal(Environment.ProcessPath, path);
                        if (provider == "agy") return Task.FromResult(ModelCatalog.Unsupported);
                        probes++;
                        return Task.FromResult(catalog);
                    }
                };
                async Task<JsonElement> Status() =>
                    JsonSerializer.SerializeToElement(await settings.DescribeAsync(role, default), JsonSerializerOptions.Web);
                async Task<bool> Active() => role == "curator"
                    ? await settings.CuratorAsync(default) is not null
                    : (await settings.VerifierAsync(default)).Route is not null;

                configuration[$"{section}:Enabled"] = "false";
                await Status();
                Assert.Equal(0, probes);
                await settings.DescribeAsync(role, default, pickerOpen: true);
                Assert.Equal(1, probes);
                configuration[$"{section}:Enabled"] = "true";
                var primary = new ProviderRequest("copilot", "gpt-13.2");
                var fallback = new ProviderRequest("agy", null, "copilot", "gpt-13.2");
                Assert.True(await settings.SaveAsync(role, primary, default));
                Assert.True(await Active());
                Assert.Equal("gpt-13.2", (await Status()).GetProperty("model").GetString());
                catalog = new(["gpt-13.3"], "Discovered");
                Assert.False(await Active());
                var stale = await Status();
                Assert.True(stale.GetProperty("stale").GetBoolean());
                Assert.True(stale.GetProperty("modelHidden").GetBoolean());
                Assert.DoesNotContain("gpt-13.2", stale.GetRawText());
                Assert.False(await settings.SaveAsync(role, primary, default));
                Assert.False(await settings.SaveAsync(role, fallback, default));
                Assert.True(await settings.SaveAsync(role, fallback with { FallbackModel = "gpt-13.3" }, default));
                catalog = ModelCatalog.Unsupported;
                Assert.True(await Active());
                Assert.True((await Status()).GetProperty("fallbackModelHidden").GetBoolean());
                Assert.False(await settings.SaveAsync(role, primary, default));
                Assert.True(await settings.SaveAsync(role, new("copilot"), default));
                Assert.True(await Active());
                catalog = ModelCatalog.SignedOut;
                Assert.False(await Active());
                Assert.False(await settings.SaveAsync(role, new("copilot"), default));
                Assert.Contains("Not signed in", (await Status()).GetRawText());

                configuration[$"{section}:AllowedProviders"] = "agy";
                probes = 0;
                Assert.False(await Active());
                Assert.False(await settings.SaveAsync(role, primary, default));
                Assert.False(await settings.SaveAsync(role, fallback, default));
                var restricted = await Status();
                Assert.Equal(4, restricted.GetProperty("providers").GetArrayLength());
                Assert.Equal(0, probes);
            }
        });
    }
}
