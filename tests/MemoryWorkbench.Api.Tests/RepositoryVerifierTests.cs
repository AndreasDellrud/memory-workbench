using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed class RepositoryVerifierTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "/bin/sh")]
    public async Task PresentPathsRequireConcreteEvidenceRegardlessOfRecordedHash(bool enabled, string? provider)
    {
        using var repository = new RepositoryFixture();
        repository.Write("actual.txt", "one\ntwo\n");
        repository.Commit();
        repository.Write("actual.txt", "uncommitted change\n");
        var hash = TrustedVerificationIdentity.ClaimContentSha256("one\ntwo\n");
        var candidates = new[]
        {
            Claim("matching", "actual.txt#L2", hash),
            Claim("mismatching", "actual.txt", new string('a', 64)),
            Claim("no-hash", "actual.txt")
        };

        var results = await repository.Verifier(enabled, provider).ExamineAsync("example", candidates, default);

        Assert.Equal(candidates.Select(candidate => candidate.Id), results.Select(result => result.TargetMemoryId));
        Assert.All(results, AssertUnavailable);
    }

    [Fact]
    public async Task RejectsUnsafeOrUnverifiableCitations()
    {
        using var repository = new RepositoryFixture();
        repository.Write("actual.txt", "one\n");
        repository.Write("space name.txt", "one\n");
        File.CreateSymbolicLink(Path.Combine(repository.Root, "link.txt"), "actual.txt");
        Directory.CreateSymbolicLink(Path.Combine(repository.Root, "directory-link"), ".");
        repository.Commit();
        var hash = TrustedVerificationIdentity.ClaimContentSha256("one\n");
        var candidates = new[]
        {
            Claim("parent", "../actual.txt", hash),
            Claim("absolute", Path.Combine(repository.Root, "actual.txt"), hash),
            Claim("symlink", "link.txt", hash),
            Claim("dir-symlink", "directory-link/actual.txt", hash),
            Claim("wildcard", "*.txt", hash),
            Claim("escaped", "space%20name.txt", hash),
            Claim("invalid-line", "actual.txt#L2", hash),
            Claim("unverifiable", "actual.txt"),
            Claim("other-scope", "space name.txt", hash) with { Project = "EXAMPLE" }
        };

        var results = await repository.Verifier(enabled: true, provider: "/bin/sh")
            .ExamineAsync("example", candidates, default);

        Assert.Equal(candidates[..^1].Select(candidate => candidate.Id), results.Select(result => result.TargetMemoryId));
        Assert.All(results, AssertUnavailable);
    }

    private static void AssertUnavailable(TrustedVerificationExamination result)
    {
        Assert.Equal(VerificationExaminationStatus.Unavailable, result.Status);
        Assert.Null(result.Outcome);
    }

    [Fact]
    public async Task SnapshotKeepsOriginalCommitWhenHeadMoves()
    {
        using var repository = new RepositoryFixture();
        repository.Write("nested/file.txt", "before\n");
        var firstCommit = repository.Commit();
        var snapshot = await RepositorySnapshot.OpenAsync(repository.Root, default);
        Assert.NotNull(snapshot);
        repository.Write("nested/file.txt", "after\n");
        Assert.NotEqual(firstCommit, repository.Commit());

        var input = await snapshot.ReadAsync(Claim("pinned", "nested/file.txt"), default);

        Assert.NotNull(input);
        Assert.Equal(firstCommit, input.Commit);
        Assert.Equal(["before"], input.Lines);
    }

    [Fact]
    public async Task MissingPathsAreStaleUnlessCitedCommitIsUnreachable()
    {
        using var repository = new RepositoryFixture();
        repository.Write("removed.txt", "before\n");
        var oldCommit = repository.Commit();
        File.Delete(Path.Combine(repository.Root, "removed.txt"));
        repository.Write("current.txt", "now\n");
        var head = repository.Commit();
        repository.Write("untracked.txt", "only in the worktree\n");
        var removed = Claim("removed", "removed.txt");
        removed = removed with { Evidence = removed.Evidence with { SourceId = oldCommit } };
        var unknown = Claim("unknown", "unknown.txt");
        unknown = unknown with { Evidence = unknown.Evidence with { SourceId = oldCommit } };
        var untracked = Claim("untracked", "untracked.txt");
        var invalidCommit = Claim("invalid-commit", "missing.txt");
        invalidCommit = invalidCommit with { Evidence = invalidCommit.Evidence with { SourceId = new string('a', 40) } };

        var unreachable = Claim("unreachable", "missing.txt");
        unreachable = unreachable with { Evidence = unreachable.Evidence with { SourceId = repository.CreateOrphanCommit() } };

        var results = await repository.Verifier().ExamineAsync("example",
            [removed, unknown, untracked, invalidCommit, unreachable], default);

        void AssertStale(TrustedVerificationExamination item, string path)
        {
            Assert.Equal(VerificationExaminationStatus.Examined, item.Status);
            Assert.Equal(VerificationOutcome.Stale, item.Outcome);
            Assert.Equal(head, item.Evidence.SourceId);
            Assert.Equal(path, item.Evidence.Locator);
        }

        Assert.Collection(results,
            item => AssertStale(item, "removed.txt"),
            item => AssertStale(item, "unknown.txt"),
            item => AssertStale(item, "untracked.txt"),
            AssertUnavailable,
            AssertUnavailable);
    }

    [Theory]
    [InlineData("example", "EXAMPLE")]
    [InlineData("unmapped", "example")]
    [InlineData("personal", "personal")]
    [InlineData("owner:andreas", "owner:andreas")]
    public async Task SkipsScopesWithoutAnExactProjectMapping(string scope, string mappedScope)
    {
        using var repository = new RepositoryFixture();
        repository.Write("actual.txt", "one\n");
        repository.Commit();
        var claim = Claim("test", "missing.txt") with { Project = scope };

        Assert.Empty(await repository.Verifier(mappedScope: mappedScope).ExamineAsync(scope, [claim], default));
    }

    [Fact]
    public async Task SkipsOwnerCorrectionsInMappedProjectScope()
    {
        using var repository = new RepositoryFixture();
        repository.Write("actual.txt", "one\n");
        repository.Commit();
        var claim = Claim("owner", "missing.txt") with { Authority = MemoryAuthority.OwnerCorrection };

        Assert.Empty(await repository.Verifier().ExamineAsync("example", [claim], default));
    }

    [Fact]
    public async Task ExcerptsUseCitedAncestorAndHeadWithoutChangingCheckoutFiles()
    {
        using var repository = new RepositoryFixture();
        repository.Write("settings.txt", "port=80");
        var ancestor = repository.Commit();
        repository.Write("settings.txt", "port=443");
        var head = repository.Commit();
        repository.Write("settings.txt", "uncommitted");
        var claim = Claim("port", "settings.txt#L1");
        claim = claim with { Evidence = claim.Evidence with { SourceId = ancestor } };

        string[] Fingerprints() => Directory.EnumerateFiles(repository.Root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => path + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))
            .ToArray();

        var before = Fingerprints();
        var snapshot = await RepositorySnapshot.OpenAsync(repository.Root, default);
        var input = await snapshot!.ReadAsync(claim, default);
        Assert.NotNull(input);
        Assert.Equal(ancestor, input.CitedCommit);
        Assert.NotNull(input.CitedLines);
        Assert.Equal(["port=80"], input.CitedLines);
        Assert.Equal(head, input.Commit);
        Assert.Equal(["port=443"], input.Lines);
        Assert.Equal(before, Fingerprints());
    }

    [Fact]
    public async Task RejectsLinkedRootAndExternalGitObjectStores()
    {
        using var repository = new RepositoryFixture();
        repository.Write("file.txt", "evidence");
        repository.Commit();
        var parent = Directory.CreateTempSubdirectory("repository-link-");
        try
        {
            var link = Directory.CreateSymbolicLink(Path.Combine(parent.FullName, "checkout"), repository.Root);
            Assert.Null(await RepositorySnapshot.OpenAsync(link.FullName, default));
            var alternates = Path.Combine(repository.Root, ".git", "objects", "info", "alternates");
            File.WriteAllText(alternates, parent.FullName);
            Assert.Null(await RepositorySnapshot.OpenAsync(repository.Root, default));
        }
        finally
        {
            parent.Delete(true);
        }
    }

    [Fact]
    public async Task HonorsCallerCancellation()
    {
        using var repository = new RepositoryFixture();
        var claim = Claim("test", "actual.txt");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repository.Verifier().ExamineAsync("example", [claim], cancellation.Token));
    }

    [Fact]
    public async Task ConcreteCliVerdictsReachTheScopeVerificationPlanner()
    {
        using var repository = new RepositoryFixture();
        const string quote = "The service listens on port 8080.";
        repository.Write("service.txt", quote + "\n");
        var head = repository.Commit();
        repository.Write("service.txt", "The service listens on port 9090.\n");
        var digest = TrustedVerificationIdentity.ClaimContentSha256(quote + "\n");
        var supported = Claim("supported", "service.txt#L1", new string('0', 64)) with { Text = quote };
        var refuted = Claim("refuted", "service.txt#L1", digest) with { Text = "The service listens on port 9090." };
        var candidates = new[] { supported, refuted };
        var response = JsonSerializer.Serialize(new[]
        {
            CliVerdict(supported, "Supported", "service.txt", quote, "The committed line specifies port 8080."),
            CliVerdict(refuted, "Contradicted", "service.txt", quote, "The committed port is 8080 rather than 9090.")
        });
        var executable = repository.WriteCli($"""
            cat >/dev/null
            cat <<'JSON'
            {response}
            JSON
            """);

        var examinations = await repository.Verifier(enabled: true, provider: "codex", executable: executable)
            .ExamineAsync("example", candidates, default);
        var command = new MemoryMaintenanceCommand("cli-verification", "example", MaintenanceRole.Verifier, 2,
            DateTimeOffset.UtcNow, VerifyScope: true)
        { VerificationCandidates = candidates };
        var plan = new MemoryMaintenancePlanner().Plan(command, candidates, examinations);

        Assert.Collection(plan.Transitions,
            transition =>
            {
                Assert.Equal(supported.Id, transition.After.Id);
                Assert.Equal(MemoryVerification.Supported, transition.After.Verification);
            },
            transition =>
            {
                Assert.Equal(refuted.Id, transition.After.Id);
                Assert.Equal(MemoryVerification.Refuted, transition.After.Verification);
            });
        Assert.All(plan.Assessments, assessment =>
        {
            Assert.Equal(VerificationExaminationStatus.Examined, assessment.Status);
            Assert.Equal(head, assessment.Evidence.SourceId);
            Assert.Equal("service.txt#L1-L1", assessment.Evidence.Locator);
            Assert.Equal(digest, assessment.ArtifactSha256);
        });
    }

    [Fact]
    public async Task AdvisorBatchesShareOneDeadline()
    {
        using var repository = new RepositoryFixture();
        repository.Write("actual.txt", "one\n");
        repository.Commit();
        var candidates = Enumerable.Range(0, 17)
            .Select(index => Claim($"claim-{index}", "actual.txt") with { Text = "one" }).ToArray();
        var firstResponse = JsonSerializer.Serialize(new[]
        {
            CliVerdict(candidates[0], "Supported", "actual.txt", "one", "The committed line reads one.")
        });
        var secondResponse = JsonSerializer.Serialize(new[]
        {
            CliVerdict(candidates[8], "Supported", "actual.txt", "one", "The committed line reads one.")
        });
        var firstStarted = Path.Combine(repository.Root, "first-started");
        var secondStarted = Path.Combine(repository.Root, "second-started");
        var releaseFirst = Path.Combine(repository.Root, "release-first");
        var releaseSecond = Path.Combine(repository.Root, "release-second");
        var executable = repository.WriteCli($"""
            cat >/dev/null
            if [ ! -f '{firstStarted}' ]; then
              touch '{firstStarted}'
              while [ ! -f '{releaseFirst}' ]; do sleep 0.02; done
              cat <<'JSON'
            {firstResponse}
            JSON
            else
              touch '{secondStarted}'
              while [ ! -f '{releaseSecond}' ]; do sleep 0.02; done
              cat <<'JSON'
            {secondResponse}
            JSON
            fi
            """);

        var clock = new ManualTimeProvider();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = repository.Verifier(enabled: true, provider: "codex", executable: executable, timeProvider: clock)
            .ExamineAsync("example", candidates, guard.Token);
        IReadOnlyList<TrustedVerificationExamination> results;
        try
        {
            await WaitForFileAsync(firstStarted, guard.Token);
            clock.Advance(TimeSpan.FromSeconds(40));
            File.WriteAllText(releaseFirst, "");
            await WaitForFileAsync(secondStarted, guard.Token);
            clock.Advance(TimeSpan.FromSeconds(21));
            results = await pending;
        }
        finally
        {
            await guard.CancelAsync();
            try
            {
                await pending;
            }
            catch (OperationCanceledException) when (guard.IsCancellationRequested)
            {
            }
        }

        Assert.Equal(candidates.Take(16).Select(candidate => candidate.Id), results.Select(result => result.TargetMemoryId));
        Assert.Equal(VerificationOutcome.Supports, results[0].Outcome);
        AssertUnavailable(results[^1]);
    }

    private static object CliVerdict(AgentMemoryRecord claim, string outcome, string path, string quote, string rationale) =>
        new { id = claim.Id, outcome, path, firstLine = 1, lastLine = 1, quote, rationale };

    private static async Task WaitForFileAsync(string path, CancellationToken token)
    {
        while (!File.Exists(path))
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private TimeSpan elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                var timer = new ManualTimer(callback, state, elapsed + dueTime);
                timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan duration)
        {
            ManualTimer[] due;
            lock (gate)
            {
                elapsed += duration;
                due = timers.Where(timer => timer.Due <= elapsed).ToArray();
                timers.RemoveAll(timer => timer.Due <= elapsed);
            }
            foreach (var timer in due)
                timer.Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            private int disposed;
            public TimeSpan Due => due;

            public void Fire()
            {
                if (Volatile.Read(ref disposed) == 0)
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => Interlocked.Exchange(ref disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    internal static AgentMemoryRecord Claim(string id, string locator, string? hash = null) =>
        AgentMemoryFactory.Create(new AgentMemorySubmission
        {
            SubmissionId = id,
            Project = "example",
            Text = "Example repository claim.",
            SubmittedBy = "unit-test",
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence
            {
                SourceType = "git",
                SourceId = "example",
                Locator = locator,
                Sha256 = hash
            }
        }, DateTimeOffset.UtcNow) with
        { Lifecycle = MemoryLifecycle.Active };

    internal sealed class RepositoryFixture : IDisposable
    {
        public string Root { get; }

        public RepositoryFixture()
        {
            Root = Directory.CreateTempSubdirectory("repository-verifier-").FullName;
            Git("init", "--template=");
        }

        public RepositoryVerifier Verifier(bool enabled = false, string? provider = null, string mappedScope = "example",
            string? executable = null, TimeProvider? timeProvider = null) =>
            new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Verifier:ScopeRepositories:{mappedScope}"] = Root,
                ["Verifier:Enabled"] = enabled.ToString(),
                ["Verifier:Provider"] = provider,
                ["Verifier:Executable"] = executable
            }).Build(), timeProvider);

        public string WriteCli(string script)
        {
            var path = Path.Combine(Root, "fake-verifier");
            File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        public void Write(string file, string text)
        {
            var path = Path.Combine(Root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }

        public string Commit()
        {
            Git("add", "--all");
            Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "Fixture");
            return Git("rev-parse", "HEAD").Trim();
        }

        public string CreateOrphanCommit() =>
            Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit-tree", Git("rev-parse", "HEAD^{tree}").Trim(), "-m", "Unreachable fixture").Trim();

        private string Git(params string[] args)
        {
            var info = VerificationProcess.Create(ProviderRuntime.DefaultExecutable("git"), Root);
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, stderr);
            return stdout;
        }

        public void Dispose()
        {
            var objects = Path.Combine(Root, ".git", "objects");
            if (OperatingSystem.IsWindows() && Directory.Exists(objects))
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var file in Directory.EnumerateFiles(objects, "*", options))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}
