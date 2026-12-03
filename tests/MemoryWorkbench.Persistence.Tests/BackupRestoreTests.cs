using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed class BackupRestoreTests
{
    [BackupFact]
    public async Task Committed_data_roundtrip_preserves_bytes_semantics_and_point_in_time_limits()
    {
        await using var fixture = new BackupFixture();
        var source = await fixture.CreateDatabaseAsync("mwb_backup_");
        string archiveId;
        string deletedId;
        string correctedId;
        using (var store = fixture.OpenStore(source))
        {
            var repository = new WorkbenchRepository(store);
            var bytes = Encoding.UTF8.GetBytes("""
                {"format":"memory-workbench-synthetic-session-v1","synthetic":true,"source_id":"synthetic-backup","project":"backup-fixture","records":[{"id":"r1","sequence":1,"actor":"agent","kind":"claim","text":"Original rationale: offline operation matters — 界. Synthetic source secret: fixture-source-secret."},{"id":"r2","sequence":2,"actor":"owner","kind":"request","text":"An unapplied request remains pending."}]}
                """);
            var archive = Archive(bytes);
            archiveId = archive.Id;
            await repository.ArchiveAsync(archive, default);
            var parsed = new SessionFixtureParser().Parse(bytes);
            var candidates = new FixtureCandidateExtractor().Extract(parsed, archive.Id);
            await repository.StoreCandidatesAsync(archive.Id, parsed, candidates, default);
            await repository.ReviewCandidateAsync(archive.Id, candidates[0].Id, ReviewDecision.Accepted, "synthetic-reviewer", default);

            var deleted = Archive([.. bytes, (byte)' ']);
            deletedId = deleted.Id;
            await repository.ArchiveAsync(deleted, default);
            await repository.SetReviewedAsync(deleted.Id, default);
            var removed = await repository.DeleteSourceAsync(deleted.Id, deleted.Sha256,
                $"ingest-v2-{deleted.Id}", DateTimeOffset.UtcNow, default);
            Assert.Equal(SourceDeletionOutcome.Deleted, removed.Outcome);

            var memory = new AgentMemoryRepository(store);
            var original = await memory.SubmitAsync(Observation("original", "The service must run offline."), DateTimeOffset.UtcNow, default);
            correctedId = original.Memory.Id;
            await memory.SubmitAsync(Observation("agent-original", "Old constraint: a separate process is unnecessary."), DateTimeOffset.UtcNow, default);
            await memory.RunMaintenanceAsync(new MemoryMaintenanceCommand("curator-initial", "backup-fixture", MaintenanceRole.Curator, 100, DateTimeOffset.UtcNow), new MemoryMaintenancePlanner(), default);
            await memory.ApplyOwnerCorrectionAsync(new OwnerMemoryCorrection("owner-correction", correctedId, "backup-fixture",
                "The owner permits a local sidecar under the changed constraint.", "synthetic-owner", "Updated requirement",
                Evidence("owner-decision/1")), DateTimeOffset.UtcNow, default);
            await memory.SubmitAsync(Observation("agent-correction", "Updated evidence: the separate process has an explicit purpose.") with
            {
                Kind = AgentMemoryKind.Correction,
                RelatedMemoryId = AgentMemoryFactory.MemoryId("backup-fixture", "agent-original")
            }, DateTimeOffset.UtcNow, default);
            await memory.RunMaintenanceAsync(new MemoryMaintenanceCommand("curator-correction", "backup-fixture", MaintenanceRole.Curator, 100, DateTimeOffset.UtcNow), new MemoryMaintenancePlanner(), default);
            // Deliberately retain pending data: an artifact is not a drained-work receipt.
            await memory.SubmitAsync(Observation("pending", "This observation has not been maintained."), DateTimeOffset.UtcNow, default);
            await using var session = store.LightweightSession();
            session.Store(new MemoryVerificationAssessment
            {
                Id = "synthetic-assessment",
                RunId = "verifier-fixture",
                Project = "backup-fixture",
                ReportMemoryId = "reported-evidence",
                TargetMemoryId = correctedId,
                Status = VerificationExaminationStatus.Unavailable,
                VerifierIdentity = "synthetic-verifier",
                Evidence = Evidence("unavailable/1"),
                ArtifactSha256 = new string('a', 64),
                TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256("The service must run offline."),
                VerifierPolicyVersion = "synthetic-backup-fixture/v1",
                ExaminedAtUtc = DateTimeOffset.UtcNow,
                Explanation = "Synthetic unavailable evidence remains uncertainty, not verified support."
            });
            await session.SaveChangesAsync();
        }
        await fixture.ExecuteAsync(source, "CREATE TABLE public.whole_database_probe(value text); INSERT INTO public.whole_database_probe VALUES ('synthetic sentinel')");
        var before = await fixture.SnapshotAsync(source);
        var artifact = Path.Combine(fixture.Directory, "artifact with spaces\\backslash\nnewline");
        var backup = await fixture.RunAsync("backup-local.sh", source, artifact);
        Assert.Equal(0, backup.ExitCode);
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(artifact, "manifest.json")))!;
        Assert.Equal("NotEstablished", manifest["workflowRecovery"]!.GetValue<string>());
        Assert.True(manifest["daprQueueHistoryExcluded"]!.GetValue<bool>());
        Assert.True(manifest["acknowledgedButUnappliedWorkMayExist"]!.GetValue<bool>());
        Assert.False(manifest["connectionCredentialsIncluded"]!.GetValue<bool>());
        Assert.Contains("unredacted", manifest["sourceContentWarning"]!.GetValue<string>());
        Assert.DoesNotContain(BackupFixture.Password, manifest.ToJsonString());

        var destination = fixture.NewName("mwb_inspect_");
        var restore = await fixture.RunAsync("restore-local.sh", source, artifact, destination);
        Assert.Equal(0, restore.ExitCode);
        Assert.Contains("No app was started; workflowRecovery=NotEstablished", restore.Output);
        Assert.Equal(before, await fixture.SnapshotAsync(destination));
        Assert.Equal(before, await fixture.SnapshotAsync(source));
        Assert.Equal("synthetic sentinel", await fixture.ScalarAsync(destination, "SELECT value FROM public.whole_database_probe"));
        using (var restored = fixture.OpenStore(destination))
        {
            var repository = new WorkbenchRepository(restored);
            var original = await repository.GetArchiveAsync(archiveId, default);
            Assert.NotNull(original);
            Assert.Contains("fixture-source-secret", Encoding.UTF8.GetString(original.OriginalBytes));
            Assert.Equal(archiveId, Convert.ToHexStringLower(SHA256.HashData(original.OriginalBytes)));
            Assert.Equal(IngestionStatus.AwaitingReview, (await repository.GetIngestionAsync(archiveId, default))!.Status);
            Assert.Null(await repository.GetArchiveAsync(deletedId, default));
            var tombstone = await repository.GetSourceDeletionAsync(deletedId, default);
            Assert.NotNull(tombstone);
            await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => repository.ArchiveAsync(
                original with { Id = deletedId, Sha256 = deletedId }, default));
            var memory = new AgentMemoryRepository(restored);
            var context = new ProjectContextComposer().Compose("backup-fixture",
                await repository.GetCandidatesForProjectAsync("backup-fixture", default), await memory.GetForProjectAsync("backup-fixture", default));
            Assert.Contains(context.SupersededMemories, record => record.Id == correctedId && record.Text == "The service must run offline.");
            Assert.Contains(context.Memories, record => record.Authority == MemoryAuthority.OwnerCorrection);
            Assert.Contains(context.Memories, record => record.Authority == MemoryAuthority.AgentCorrection);
            Assert.DoesNotContain(context.Memories, record => record.SubmissionId == "pending");
            var pendingJobId = AcceptedMaintenanceRequest.RequestId(
                AgentMemoryFactory.MemoryId("backup-fixture", "pending"), AcceptedMaintenanceRequest.InitialAttemptId);
            await using var query = restored.QuerySession();
            Assert.NotNull(await query.LoadAsync<DurableJob>(pendingJobId));
            Assert.Equal(2, (await memory.GetMaintenanceRunsAsync("backup-fixture", default)).Count);
            Assert.Single(await memory.GetVerificationAssessmentsAsync(correctedId, default));
            Assert.NotEmpty(await memory.GetHistoryAsync(correctedId, default));
            // Restored Marten schema/functions/version columns remain usable, not just readable JSON.
            await memory.SubmitAsync(Observation("after-restore", "A new isolated inspection write."), DateTimeOffset.UtcNow, default);
        }

        // Later correction/deletion are deliberately outside the older point-in-time artifact.
        using (var store = fixture.OpenStore(source))
        {
            var repository = new WorkbenchRepository(store);
            await repository.SetReviewedAsync(archiveId, default);
            Assert.Equal(SourceDeletionOutcome.Deleted, (await repository.DeleteSourceAsync(archiveId, archiveId,
                $"ingest-v2-{archiveId}", DateTimeOffset.UtcNow, default)).Outcome);
            await new AgentMemoryRepository(store).ApplyOwnerCorrectionAsync(new OwnerMemoryCorrection(
                "post-backup-correction", AgentMemoryFactory.MemoryId("backup-fixture", "agent-correction"),
                "backup-fixture", "A later decision exists only after the snapshot.", "synthetic-owner", "Later decision",
                Evidence("owner-decision/later")), DateTimeOffset.UtcNow, default);
        }
        var olderDestination = fixture.NewName("mwb_inspect_");
        Assert.Equal(0, (await fixture.RunAsync("restore-local.sh", source, artifact, olderDestination)).ExitCode);
        using var older = fixture.OpenStore(olderDestination);
        Assert.NotNull(await new WorkbenchRepository(older).GetArchiveAsync(archiveId, default));
        Assert.Null(await new AgentMemoryRepository(older).GetAsync(AgentMemoryFactory.MemoryId("backup-fixture", "post-backup-correction"), default));
        Assert.Equal(before, await fixture.SnapshotAsync(olderDestination));
    }

    [BackupFact]
    public async Task Unsafe_incomplete_or_incompatible_artifacts_are_refused_without_overwriting_data()
    {
        await using var fixture = new BackupFixture();
        var source = await fixture.CreateDatabaseAsync("mwb_inspect_");
        await fixture.ExecuteAsync(source, "CREATE SCHEMA memory_workbench; CREATE TABLE memory_workbench.sentinel(value text); INSERT INTO memory_workbench.sentinel VALUES ('source unchanged')");
        var before = await fixture.SnapshotAsync(source);
        var artifact = Path.Combine(fixture.Directory, "artifact");
        Assert.Equal(0, (await fixture.RunAsync("backup-local.sh", source, artifact)).ExitCode);
        Assert.NotEqual(0, (await fixture.RunAsync("backup-local.sh", source, artifact)).ExitCode);
        var relocated = Path.Combine(fixture.Directory, "moved\\backup\nartifact");
        System.IO.Directory.Move(artifact, relocated);
        artifact = relocated;
        var dumpBytes = await File.ReadAllBytesAsync(Path.Combine(artifact, "database.dump"));
        var manifestText = await File.ReadAllTextAsync(Path.Combine(artifact, "manifest.json"));
        var existing = await fixture.CreateDatabaseAsync("mwb_inspect_");
        await fixture.ExecuteAsync(existing, "CREATE TABLE public.sentinel(value int); INSERT INTO public.sentinel VALUES (17)");
        Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, existing)).ExitCode);
        Assert.Equal("17", await fixture.ScalarAsync(existing, "SELECT value::text FROM public.sentinel"));
        var sameDestination = await fixture.RunAsync("restore-local.sh", source, artifact, source);
        Assert.NotEqual(0, sameDestination.ExitCode);
        Assert.Contains("Inspection destination must differ from the source database.", sameDestination.Output);
        Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, "--complete")).ExitCode);

        foreach (var property in new[] { "format", "toolRevision", "postgresMajor", "workflowRecovery", "connectionCredentialsIncluded" })
        {
            var changed = JsonNode.Parse(manifestText)!;
            changed[property] = property switch
            {
                "postgresMajor" => JsonValue.Create(17),
                "connectionCredentialsIncluded" => JsonValue.Create(true),
                "toolRevision" => JsonValue.Create(new string('0', 40)),
                _ => JsonValue.Create("Complete")
            };
            await File.WriteAllTextAsync(Path.Combine(artifact, "manifest.json"), changed.ToJsonString());
            var target = fixture.NewName("mwb_inspect_");
            Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, target)).ExitCode);
            Assert.False(await fixture.ExistsAsync(target));
        }
        await File.WriteAllTextAsync(Path.Combine(artifact, "manifest.json"), manifestText);
        var badHash = JsonNode.Parse(manifestText)!;
        badHash["archive"]!["sha256"] = new string('0', 64);
        await File.WriteAllTextAsync(Path.Combine(artifact, "manifest.json"), badHash.ToJsonString());
        var checksumTarget = fixture.NewName("mwb_inspect_");
        Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, checksumTarget)).ExitCode);
        Assert.False(await fixture.ExistsAsync(checksumTarget));
        await File.WriteAllTextAsync(Path.Combine(artifact, "manifest.json"), manifestText);
        await File.WriteAllBytesAsync(Path.Combine(artifact, "database.dump"), dumpBytes[..(dumpBytes.Length / 2)]);
        var truncatedTarget = fixture.NewName("mwb_inspect_");
        Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, truncatedTarget)).ExitCode);
        Assert.False(await fixture.ExistsAsync(truncatedTarget));
        await File.WriteAllBytesAsync(Path.Combine(artifact, "database.dump"), dumpBytes);
        var invalidArchive = Encoding.UTF8.GetBytes("synthetic invalid custom archive");
        await File.WriteAllBytesAsync(Path.Combine(artifact, "database.dump"), invalidArchive);
        var invalidManifest = JsonNode.Parse(manifestText)!;
        invalidManifest["archive"]!["bytes"] = invalidArchive.Length;
        invalidManifest["archive"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(invalidArchive));
        await File.WriteAllTextAsync(Path.Combine(artifact, "manifest.json"), invalidManifest.ToJsonString());
        var invalidTarget = fixture.NewName("mwb_inspect_");
        Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, invalidTarget)).ExitCode);
        Assert.False(await fixture.ExistsAsync(invalidTarget));
        await File.WriteAllBytesAsync(Path.Combine(artifact, "database.dump"), dumpBytes);
        File.Delete(Path.Combine(artifact, "manifest.json"));
        Assert.NotEqual(0, (await fixture.RunAsync("restore-local.sh", source, artifact, fixture.NewName("mwb_inspect_"))).ExitCode);
        Assert.Equal(before, await fixture.SnapshotAsync(source));
    }

    [BackupFact]
    public async Task Data_restore_failure_after_database_creation_rolls_back_objects_without_reporting_success()
    {
        await using var fixture = new BackupFixture();
        var source = await fixture.CreateDatabaseAsync("mwb_backup_");
        // The valid source dump restores its DDL, then COPY violates this constraint in a differently named DB.
        await fixture.ExecuteAsync(source, $"""
            CREATE SCHEMA memory_workbench;
            CREATE FUNCTION memory_workbench.source_database_only() RETURNS boolean
            LANGUAGE sql STABLE AS $$ SELECT current_database() = '{source}' $$;
            CREATE TABLE memory_workbench.rollback_probe(
                value text CHECK (memory_workbench.source_database_only()));
            INSERT INTO memory_workbench.rollback_probe VALUES ('synthetic rollback sentinel');
            """);
        var before = await fixture.SnapshotAsync(source);
        var artifact = Path.Combine(fixture.Directory, "rollback artifact");
        var backup = await fixture.RunAsync("backup-local.sh", source, artifact);
        Assert.True(backup.ExitCode == 0, backup.Output);
        var destination = fixture.NewName("mwb_inspect_");
        var restore = await fixture.RunAsync("restore-local.sh", source, artifact, destination);

        Assert.NotEqual(0, restore.ExitCode);
        Assert.Contains("check constraint", restore.Output);
        Assert.DoesNotContain("inspection restore succeeded", restore.Output);
        Assert.True(await fixture.ExistsAsync(destination));
        Assert.Equal("0", await fixture.ScalarAsync(destination,
            "SELECT count(*)::text FROM pg_namespace WHERE nspname = 'memory_workbench'"));
        Assert.Equal("0", await fixture.ScalarAsync(destination,
            "SELECT count(*)::text FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')"));
        Assert.Equal(before, await fixture.SnapshotAsync(source));
    }

    private static MemoryEvidence Evidence(string locator) => new()
    { SourceType = "synthetic-backup", SourceId = "synthetic-session", Locator = locator };

    private static AgentMemorySubmission Observation(string id, string text) => new()
    {
        SubmissionId = id,
        Project = "backup-fixture",
        Text = text,
        SubmittedBy = "synthetic-agent",
        Kind = AgentMemoryKind.Observation,
        Evidence = Evidence("turn/" + id),
        Uncertainty = "Fixture assertion, not execution authority."
    };

    private static SourceArchive Archive(byte[] bytes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new SourceArchive
        { Id = hash, Sha256 = hash, OriginalBytes = bytes, FileName = "synthetic.json", ContentType = "application/json", ArchivedAtUtc = DateTimeOffset.UtcNow };
    }

    private sealed class BackupFactAttribute : FactAttribute
    {
        public BackupFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_BACKUP_TEST_PORT")))
            {
                Skip = "Run scripts/test-backup-restore.sh to use a fresh isolated synthetic PostgreSQL server.";
            }
        }
    }

    private sealed class BackupFixture : IAsyncDisposable
    {
        public const string Password = "synthetic-backup-test-password";
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "mwb-backup-test-" + Guid.NewGuid().ToString("N"));
        private readonly List<string> _databases = [];
        private readonly string _root;

        public BackupFixture()
        {
            _root = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(_root, "MemoryWorkbench.slnx")))
            {
                _root = Path.GetDirectoryName(_root.TrimEnd(Path.DirectorySeparatorChar))
                    ?? throw new InvalidOperationException("Repository root not found.");
            }
            System.IO.Directory.CreateDirectory(Directory);
        }

        public string NewName(string prefix)
        {
            var name = prefix + Guid.NewGuid().ToString("N");
            _databases.Add(name);
            return name;
        }

        private static string ConnectionString(string database) => new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_BACKUP_TEST_PORT")!),
            Username = "postgres",
            Password = Password,
            Database = database,
            Pooling = false
        }.ConnectionString;

        public async Task<string> CreateDatabaseAsync(string prefix)
        {
            var name = NewName(prefix);
            await ExecuteAsync("postgres", $"CREATE DATABASE \"{name}\" TEMPLATE template0");
            return name;
        }

        public IDocumentStore OpenStore(string database) => DocumentStore.For(options =>
        {
            options.Connection(ConnectionString(database));
            options.DatabaseSchemaName = "memory_workbench";
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<KnowledgeCandidate>().UseOptimisticConcurrency(true);
            options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
        });

        public async Task ExecuteAsync(string database, string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString(database));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<string> ScalarAsync(string database, string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString(database));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return (await command.ExecuteScalarAsync())?.ToString() ?? "";
        }

        public async Task<bool> ExistsAsync(string database) =>
            await ScalarAsync("postgres", $"SELECT EXISTS(SELECT FROM pg_database WHERE datname = '{database}')") == "True";

        public async Task<string> SnapshotAsync(string database)
        {
            await using var connection = new NpgsqlConnection(ConnectionString(database));
            await connection.OpenAsync();
            await using var tables = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='memory_workbench' ORDER BY tablename", connection);
            var names = new List<string>();
            await using (var reader = await tables.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            }
            var rows = new List<string>();
            foreach (var name in names)
            {
                await using var command = new NpgsqlCommand($"SELECT to_jsonb(t)::text FROM memory_workbench.\"{name}\" t ORDER BY to_jsonb(t)::text", connection);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) rows.Add(name + ":" + reader.GetString(0));
            }
            return string.Join('\n', rows);
        }

        public async Task<(int ExitCode, string Output)> RunAsync(string script, string source, params string[] arguments)
        {
            var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(_root, "scripts", script));
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["PGHOST"] = "127.0.0.1";
            start.Environment["PGPORT"] = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_BACKUP_TEST_PORT");
            start.Environment["PGUSER"] = "postgres";
            start.Environment["PGDATABASE"] = source;
            start.Environment.Remove("PGHOSTADDR");
            start.Environment.Remove("PGSERVICE");
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
            return (process.ExitCode, await output + await error);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var database in _databases)
            {
                await ExecuteAsync("postgres", $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
            }
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}
