using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using MemoryWorkbench.Api.Jobs;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Worker.Tests;

public sealed class AcceptedWorkRecoveryTests
{
    [WorkerPostgreSqlFact]
    public async Task Partial_phase_retry_and_concurrent_recovery_have_one_logical_outcome_per_attempt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var record = (await fixture.Memories.SubmitAsync(Observation("one"), DateTimeOffset.UtcNow, default)).Memory;
        var custom = await fixture.Requests.AcceptMaintenanceAsync(record.Id, "recovery", "custom", 7, default);
        var first = true;
        var gateway = new Gateway(async (request, token) =>
        {
            await fixture.PhaseAsync(request, MaintenanceRole.Curator, token);
            if (request.Id == custom.Id && first) { first = false; throw new IOException("synthetic interruption after committed curator"); }
            await fixture.PhaseAsync(request, MaintenanceRole.Verifier, token);
        });
        var interrupted = await new AcceptedWorkRecovery(fixture.Requests, gateway).RecoverAsync(new("recovery"), default);
        Assert.Equal(1, interrupted.Applied);
        Assert.Equal(1, interrupted.Remaining);
        Assert.Contains("RuntimeUnavailableOrDispatchUncertain", interrupted.IncompleteReasons);
        var curatorAt = (await fixture.Memories.GetMaintenanceRunAsync(custom.CuratorRunId, default))!.CompletedAtUtc;
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            new AcceptedWorkRecovery(fixture.Requests, gateway).RecoverAsync(new("recovery"), default)));
        Assert.All(results, result => Assert.Equal(0, result.Remaining));
        Assert.Equal(curatorAt, (await fixture.Memories.GetMaintenanceRunAsync(custom.CuratorRunId, default))!.CompletedAtUtc);
        var runs = await fixture.Memories.GetMaintenanceRunsAsync("recovery", default);
        Assert.Equal(4, runs.Count);
        Assert.Equal(7, runs.Single(run => run.Id == custom.VerifierRunId).MaxItems);
        var final = await new AcceptedWorkRecovery(fixture.Requests, gateway).RecoverAsync(new("recovery"), default);
        Assert.Equal(0, final.Scanned);
        Assert.Equal("NotEstablished", final.LegacyCoverage);
        Assert.Contains("LegacyCoverageNotEstablished", final.IncompleteReasons);
    }

    [WorkerPostgreSqlFact]
    public async Task Locked_job_is_skipped_and_interrupted_curator_is_reused_on_next_claim()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Memories.SubmitAsync(Observation("claim"), DateTimeOffset.UtcNow, default);
        var receipt = Assert.Single((await fixture.Requests.ReadBatchAsync("recovery", 100, 0, null, default)).Maintenance);
        var queue = new DurableJobQueue(fixture.Store);
        var curatorCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var interrupted = new CancellationTokenSource();
        var firstWorker = queue.ProcessNextAsync(async (job, cancellationToken) =>
        {
            Assert.Equal(receipt.Id, job.Id);
            await fixture.PhaseAsync(receipt, MaintenanceRole.Curator, cancellationToken);
            curatorCommitted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return true;
        }, interrupted.Token);

        try
        {
            await curatorCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var skipTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Assert.False(await queue.ProcessNextAsync((_, _) => throw new InvalidOperationException("Claim was duplicated."), skipTimeout.Token));
        }
        finally
        {
            await interrupted.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWorker);

        var curator = await fixture.Memories.GetMaintenanceRunAsync(receipt.CuratorRunId, default);
        using var meters = new TestMeterFactory();
        var maintenance = new MemoryMaintenanceExecutor(fixture.Memories, new MemoryMaintenancePlanner(),
            new AuthorizedSyntheticVerificationEvidenceReader(), new MemoryWorkbench.Telemetry.WorkbenchMetrics(meters));
        var processor = new DurableJobProcessor(fixture.Sources, fixture.Memories, fixture.Requests, maintenance,
            new SourceParserDispatcher(), new FixtureCandidateExtractor());
        Assert.True(await new DurableJobQueue(fixture.Store).ProcessNextAsync(async (job, cancellationToken) =>
        {
            await processor.ExecuteAsync(job, cancellationToken);
            return true;
        }, default));
        Assert.False(await queue.ProcessNextAsync((_, _) => throw new InvalidOperationException("Completed job survived."), default));
        Assert.Equal(AcceptedWorkState.Applied, (await fixture.Requests.ReconcileMaintenanceAsync(receipt.Id, default))!.State);
        Assert.Equal(curator!.CompletedAtUtc, (await fixture.Memories.GetMaintenanceRunAsync(receipt.CuratorRunId, default))!.CompletedAtUtc);
        Assert.NotNull(await fixture.Memories.GetMaintenanceRunAsync(receipt.VerifierRunId, default));
    }

    [WorkerPostgreSqlFact]
    public async Task Backfill_restores_pending_postgres_receipts_and_archives_without_inventing_legacy_requests()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Memories.SubmitAsync(Observation("captured"), DateTimeOffset.UtcNow, default);
        var receipt = Assert.Single((await fixture.Requests.ReadBatchAsync("recovery", 100, 0, null, default)).Maintenance);
        var (archive, candidate) = await fixture.ReviewTargetAsync();
        var review = await fixture.Requests.AcceptReviewAsync(archive, candidate, ReviewDecision.Accepted, "reviewer", default);
        const string archivedId = "pre-cutover-archive";
        await using (var session = fixture.Store.LightweightSession())
        {
            session.Delete<DurableJob>(receipt.Id);
            session.Delete<DurableJob>(review.Id);
            session.Delete<DurableJob>($"ingestion-{archive}");
            session.Store(AgentMemoryFactory.Create(Observation("pre-receipt"), DateTimeOffset.UtcNow));
            session.Store(new IngestionRecord
            {
                Id = archivedId,
                ArchiveId = archivedId,
                WorkflowInstanceId = $"ingest-{archivedId}",
                Status = IngestionStatus.Archived,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await session.SaveChangesAsync();
        }

        var queue = new DurableJobQueue(fixture.Store);
        await queue.BackfillAsync(default);
        await queue.BackfillAsync(default);
        await using var query = fixture.Store.QuerySession();
        var jobs = await query.Query<DurableJob>().ToListAsync();
        Assert.Equal(3, jobs.Count);
        Assert.Contains(jobs, job => job.Kind == DurableJobKind.Maintenance && job.TargetId == receipt.Id);
        Assert.Contains(jobs, job => job.Kind == DurableJobKind.Review && job.TargetId == review.Id);
        Assert.Contains(jobs, job => job.Kind == DurableJobKind.Ingestion && job.TargetId == archivedId);
    }

    [WorkerPostgreSqlFact]
    public async Task Cursor_pages_merge_types_and_zero_pending_never_hides_new_ingress()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (archiveId, candidateId) = await fixture.ReviewTargetAsync();
        await fixture.Requests.AcceptReviewAsync(archiveId, candidateId, ReviewDecision.Accepted, "reviewer", default);
        await fixture.Memories.SubmitAsync(Observation("second"), DateTimeOffset.UtcNow, default);
        var gateway = new Gateway(fixture.ApplyAsync)
        {
            Review = async (request, token) =>
            {
                await fixture.Sources.ReviewCandidateAsync(request.ArchiveId, request.CandidateId, request.Decision!.Value, request.Reviewer!, token);
                await fixture.Memories.SubmitAsync(Observation("late"), DateTimeOffset.UtcNow, token);
            }
        };
        var recovery = new AcceptedWorkRecovery(fixture.Requests, gateway);
        var page1 = await recovery.RecoverAsync(new("recovery", MaxItems: 1), default);
        Assert.Equal(1, page1.Scanned);
        Assert.Equal(1, page1.Applied);
        Assert.NotNull(page1.NextAfterGeneration);
        Assert.Contains("ConcurrentIngress", page1.IncompleteReasons);
        var page2 = await recovery.RecoverAsync(new("recovery", 1, page1.NextAfterGeneration!.Value, page1.CutoffGeneration), default);
        Assert.Equal(1, page2.Applied);
        Assert.Equal(0, page2.Remaining);
        Assert.Null(page2.NextAfterGeneration);
        Assert.Contains("ConcurrentIngress", page2.IncompleteReasons);
        var remaining = await fixture.Requests.ReadBatchAsync("recovery", 100, 0, null, default);
        Assert.Equal(AgentMemoryFactory.MemoryId("recovery", "late"), Assert.Single(remaining.Maintenance).MemoryId);
        var done = await recovery.RecoverAsync(new("recovery"), default);
        Assert.Equal(0, done.Remaining);
        Assert.Equal(1, done.Applied);
        Assert.DoesNotContain("ConcurrentIngress", done.IncompleteReasons);
    }

    [WorkerPostgreSqlFact]
    public async Task Runtime_outage_unknown_version_and_missing_target_remain_explicitly_incomplete()
    {
        await using var fixture = await Fixture.CreateAsync();
        var record = (await fixture.Memories.SubmitAsync(Observation("outage"), DateTimeOffset.UtcNow, default)).Memory;
        var unavailable = new Gateway((_, _) => throw new IOException("synthetic offline runtime"));
        var recovery = new AcceptedWorkRecovery(fixture.Requests, unavailable);
        var result = await recovery.RecoverAsync(new("recovery"), default);
        Assert.Equal(1, result.Remaining);
        Assert.Equal(0, result.Queued);
        Assert.Contains("RuntimeUnavailableOrDispatchUncertain", result.IncompleteReasons);
        var request = Assert.Single((await fixture.Requests.ReadBatchAsync("recovery", 1, 0, null, default)).Maintenance);
        await using (var session = fixture.Store.LightweightSession())
        {
            session.Store(request with { WorkflowVersion = 99 });
            await session.SaveChangesAsync();
        }
        result = await recovery.RecoverAsync(new("recovery"), default);
        Assert.Contains("UnsupportedWorkflowVersion", result.IncompleteReasons);
        await using (var session = fixture.Store.LightweightSession())
        {
            session.Store(request);
            session.Delete(record);
            await session.SaveChangesAsync();
        }
        var missing = new Gateway((_, _) => throw new MemoryNotFoundException(record.Id));
        result = await new AcceptedWorkRecovery(fixture.Requests, missing).RecoverAsync(new("recovery"), default);
        Assert.Contains("MissingTarget", result.IncompleteReasons);
        Assert.Equal(1, result.Remaining);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.RecoverAsync(new("recovery"), cancellation.Token));
        Assert.Single((await fixture.Requests.ReadBatchAsync("recovery", 100, 0, null, default)).Maintenance);
    }

    [WorkerPostgreSqlFact]
    public async Task Dispatch_acknowledgment_is_queued_only_and_legacy_pending_data_is_never_enrolled()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Memories.SubmitAsync(Observation("queued"), DateTimeOffset.UtcNow, default);
        var legacy = AgentMemoryFactory.Create(Observation("legacy"), DateTimeOffset.UtcNow);
        await using (var session = fixture.Store.LightweightSession())
        {
            session.Store(legacy);
            await session.SaveChangesAsync();
        }
        var result = await new AcceptedWorkRecovery(fixture.Requests, new Gateway((_, _) => Task.CompletedTask)).RecoverAsync(new("recovery"), default);
        Assert.Equal(1, result.Queued);
        Assert.Equal(0, result.Applied);
        Assert.Equal(1, result.Remaining);
        Assert.Contains("PendingApplication", result.IncompleteReasons);
        Assert.Equal("NotEstablished", result.LegacyCoverage);
        Assert.Single((await fixture.Requests.ReadBatchAsync("recovery", 100, 0, null, default)).Maintenance);
    }

    private static AgentMemorySubmission Observation(string id) => new()
    {
        SubmissionId = id,
        Project = "recovery",
        Text = "Synthetic rationale " + id,
        SubmittedBy = "synthetic-agent",
        Kind = AgentMemoryKind.Observation,
        Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "source", Locator = "record/1" }
    };

    private sealed class Gateway(Func<AcceptedMaintenanceRequest, CancellationToken, Task> maintenance) : IAcceptedWorkWorkflowGateway
    {
        public Func<AcceptedReviewRequest, CancellationToken, Task> Review { get; init; } = (_, _) => Task.CompletedTask;
        public async Task<AcceptedWorkDispatch> DispatchReviewAsync(AcceptedReviewRequest request, CancellationToken cancellationToken)
        { await Review(request, cancellationToken); return new("Running"); }
        public async Task<AcceptedWorkDispatch> DispatchMaintenanceAsync(AcceptedMaintenanceRequest request, CancellationToken cancellationToken)
        { await maintenance(request, cancellationToken); return new("Running"); }
    }

    private sealed class TestMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        private readonly System.Diagnostics.Metrics.Meter meter = new("durable-job-test");
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => meter;
        public void Dispose() => meter.Dispose();
    }

    private sealed class Fixture(string connectionString, string schema, IDocumentStore store) : IAsyncDisposable
    {
        public IDocumentStore Store => store;
        public AgentMemoryRepository Memories { get; } = new(store);
        public AcceptedWorkRepository Requests { get; } = new(store);
        public WorkbenchRepository Sources { get; } = new(store);
        public static async Task<Fixture> CreateAsync()
        {
            var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
            var schema = "mwb_recovery_" + Guid.NewGuid().ToString("N");
            var store = DocumentStore.For(options =>
            {
                options.Connection(connection); options.DatabaseSchemaName = schema;
                options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
                options.Schema.For<AcceptedWorkGeneration>();
                options.Schema.For<AcceptedReviewRequest>();
                options.Schema.For<AcceptedMaintenanceRequest>();
                options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
                options.Schema.For<MemoryMaintenanceRun>();
            });
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            return new(connection, schema, store);
        }
        public Task<MemoryMaintenanceRun> PhaseAsync(AcceptedMaintenanceRequest request, MaintenanceRole role, CancellationToken token) =>
            Memories.RunMaintenanceAsync(new(role == MaintenanceRole.Curator ? request.CuratorRunId : request.VerifierRunId,
                request.Project, role, request.MaxItems, DateTimeOffset.UtcNow), new MemoryMaintenancePlanner(), token);
        public async Task ApplyAsync(AcceptedMaintenanceRequest request, CancellationToken token)
        { await PhaseAsync(request, MaintenanceRole.Curator, token); await PhaseAsync(request, MaintenanceRole.Verifier, token); }
        public async Task<(string ArchiveId, string CandidateId)> ReviewTargetAsync()
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("""
                {"format":"memory-workbench-synthetic-session-v1","synthetic":true,"source_id":"recovery-source","project":"recovery","records":[{"id":"r1","sequence":1,"actor":"agent","kind":"claim","text":"Synthetic source rationale."}]}
                """);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var archive = new SourceArchive { Id = hash, Sha256 = hash, OriginalBytes = bytes, FileName = "synthetic.json", ContentType = "application/json", ArchivedAtUtc = DateTimeOffset.UtcNow };
            await Sources.ArchiveAsync(archive, default);
            var parsed = new SessionFixtureParser().Parse(bytes);
            var candidates = new FixtureCandidateExtractor().Extract(parsed, archive.Id);
            await Sources.StoreCandidatesAsync(archive.Id, parsed, candidates, default);
            return (archive.Id, candidates[0].Id);
        }
        public async ValueTask DisposeAsync()
        {
            store.Dispose();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
