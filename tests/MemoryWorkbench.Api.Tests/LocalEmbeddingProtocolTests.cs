using System.Diagnostics;
using MemoryWorkbench.Persistence;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class LocalEmbeddingProtocolTests
{
    [LocalInterpreterFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task Warm_worker_rejects_stale_frames_bounds_stalls_and_recovers()
    {
        var directory = Directory.CreateTempSubdirectory("embedding-protocol-");
        try
        {
            var executable = Path.Combine(directory.FullName, "worker");
            await File.WriteAllTextAsync(executable, """
                #!/usr/bin/python3 -I
                import json, os, pathlib, struct, sys, time
                folder = pathlib.Path(sys.argv[-1])
                mode = (folder / "mode").read_text()
                out = sys.stdout.buffer
                sys.stderr.buffer.write(b"x" * 131072)
                sys.stderr.buffer.flush()
                out.write(b"R")
                out.flush()
                (folder / "pid").write_text(str(os.getpid()))
                (folder / "started").write_text(mode)
                if mode == "blocked-input":
                    time.sleep(10)
                for line in sys.stdin.buffer:
                    request = json.loads(line)
                    if request["texts"] == ["late request"]:
                        while not (folder / "release").exists():
                            time.sleep(0.001)
                    if mode == "blocked-output":
                        time.sleep(10)
                    payload = struct.pack("<f", 1.0) * (384 * len(request["texts"]))
                    frame = request["requestId"].encode() + struct.pack("<I", len(payload)) + payload + b"\n"
                    out.write(frame)
                    if mode == "stale":
                        out.write(frame)
                    out.flush()
                """);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var modePath = Path.Combine(directory.FullName, "mode");
            await File.WriteAllTextAsync(modePath, "stale");
            using var provider = new LocalEmbeddingProvider(executable, directory.FullName);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            async Task<float[][]?> Encode() => await provider.EncodeAsync(["synthetic input"], deadline.Token);
            async Task AwaitSuccess()
            {
                while (await Encode() is null) await Task.Delay(20, deadline.Token);
            }

            Assert.Null(await Encode()); // Cold startup returns lexical control immediately.
            await AwaitSuccess();
            Assert.Null(await Encode()); // The previous request's extra frame must be discarded.
            foreach (var mode in new[] { "blocked-input", "blocked-output" })
            {
                await File.WriteAllTextAsync(modePath, mode);
                await Task.Delay(1400, deadline.Token);
                Assert.Null(await Encode()); // Launch a new worker after the failure backoff.
                while (await File.ReadAllTextAsync(Path.Combine(directory.FullName, "started"), deadline.Token) != mode)
                    await Task.Delay(20, deadline.Token);
                await Task.Delay(20, deadline.Token);
                var watch = Stopwatch.StartNew();
                if (mode == "blocked-input")
                {
                    var batch = Enumerable.Repeat(new string('x', 1200), 33).ToArray();
                    Assert.Null(await provider.EncodeAsync(batch, deadline.Token));
                    Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(100), "Worker must exercise the blocked pipe.");
                }
                else
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.EncodeAsync(["input"], cancel.Token));
                }
                Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250), $"Elapsed {watch.Elapsed}");
            }
            await File.WriteAllTextAsync(modePath, "healthy");
            await AwaitSuccess();
            var pidPath = Path.Combine(directory.FullName, "pid");
            var healthyPid = await File.ReadAllTextAsync(pidPath, deadline.Token);
            using var caller = new CancellationTokenSource();
            var canceled = provider.EncodeAsync(["late request"], caller.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            Assert.Null(await Encode());
            var release = Path.Combine(directory.FullName, "release");
            await File.WriteAllTextAsync(release, "", deadline.Token);
            await AwaitSuccess();
            Assert.Equal(healthyPid, await File.ReadAllTextAsync(pidPath, deadline.Token));
            File.Delete(release);
            Assert.Null(await provider.EncodeAsync(["late request"], deadline.Token));
            Assert.Null(await Encode()); // The late frame still owns the slot.
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "release"), "", deadline.Token);
            await AwaitSuccess();
            Assert.Equal(healthyPid, await File.ReadAllTextAsync(pidPath, deadline.Token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class LocalInterpreterFactAttribute : FactAttribute
    {
        public LocalInterpreterFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3"))
                Skip = "The executable pipe fault injector requires Linux and /usr/bin/python3.";
        }
    }
}
