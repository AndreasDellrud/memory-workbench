using MemoryWorkbench.Api.Jobs;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class NativeModelDiscoveryTests
{
    [Fact]
    public async Task Codex_requires_chatgpt_and_reads_complete_visible_catalog_only()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new RepositoryVerifierTests.RepositoryFixture();
        var mode = Path.Combine(fixture.Root, "mode");
        var executable = fixture.WriteCli($$"""
            exec /usr/bin/python3 -c '
            import sys, json, os
            assert os.getcwd() == os.environ["HOME"] == os.environ["CODEX_HOME"]
            assert "OPENAI_API_KEY" not in os.environ and sys.argv[1] == "app-server"
            mode = open("{{mode}}").read()
            for line in sys.stdin:
                req = json.loads(line)
                method = req["method"]
                if method == "initialize": result = {}
                elif method == "initialized": continue
                elif method == "account/read":
                    assert req["params"]["refreshToken"] is False
                    result = dict(account=dict(type="apiKey" if mode == "out" else "chatgpt", email="private"))
                elif method == "model/list":
                    assert req["params"]["includeHidden"] is False
                    if not req["params"]["cursor"] or mode == "cycle":
                        result = dict(data=[dict(model="gpt-6-luna"),dict(model="gpt-6.3-astra",hidden=True),
                            dict(model="private"),dict(model="gpt-6-private")], nextCursor="next")
                    else:
                        result = dict(data=[dict(model="gpt-6-luna"),dict(model="gpt-17.2"),dict(model="gpt-6.3-astra")])
                print(json.dumps(dict(id=req["id"],result=result)),flush=True)
            ' "$@"
            """);
        async Task<ModelCatalog> Probe(string state)
        {
            File.WriteAllText(mode, state);
            return await NativeModelDiscovery.DiscoverAsync("codex", executable, null, default);
        }
        Assert.Equal(["gpt-17.2", "gpt-6-luna"], (await Probe("in")).Models);
        Assert.Equal(ModelCatalog.SignedOut, await Probe("out"));
        Assert.Equal(ModelCatalog.Unsupported, await Probe("cycle"));
    }

    [Fact]
    public async Task Agy_discards_diagnostics_incomplete_and_oversized_results()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var fixture = new RepositoryVerifierTests.RepositoryFixture();
        Task<ModelCatalog> Probe(string tail, CancellationToken token = default) =>
            NativeModelDiscovery.DiscoverAsync("agy", fixture.WriteCli("""
                [ "$*" = "models" ] && [ "$HOME" = "$PWD" ] && [ "$TMPDIR" = "$PWD" ] || exit 1
                printf 'private\tDiagnostic\ngemini-4-neon-high\tDisplay\ngemini-4-neon-high\tDuplicate\ngemini-4-private\tSecret\n'
                """ + "\n" + tail), null, token);
        Assert.Equal(["gemini-4-neon-high"], (await Probe("head -c 262144 /dev/zero >&2")).Models);
        Assert.Equal(ModelCatalog.Unsupported, await Probe("exit 1"));
        Assert.Equal(ModelCatalog.Unsupported, await Probe("head -c 2300000 /dev/zero"));
        using var cancellation = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Probe("sleep 30", cancellation.Token).WaitAsync(TimeSpan.FromSeconds(4)));
    }
}
