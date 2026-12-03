using System.Security.Cryptography;
using System.Text;
using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed class AcceptedWorkRecoveryTests
{
    [PostgreSqlFact]
    public async Task Submission_receipt_and_outbox_commit_together_and_duplicate_retry_has_one_identity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var memory = new AgentMemoryRepository(fixture.Store);
        var submissions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            memory.SubmitAsync(Observation("one"), DateTimeOffset.UtcNow, default)));
        Assert.Single(submissions, result => result.Created);
        Assert.Single(submissions.Select(result => result.Memory.Id).Distinct());
        Assert.Single(await memory.GetHistoryAsync(submissions[0].Memory.Id, default));
        var batch = await new AcceptedWorkRepository(fixture.Store).ReadBatchAsync("recovery", 100, 0, null, default);
        var receipt = Assert.Single(batch.Maintenance);
        Assert.Equal(1, batch.CutoffGeneration);
        Assert.Equal("submission", receipt.AttemptId);
        Assert.Equal(100, receipt.MaxItems);
        Assert.Equal(AcceptedWorkState.Pending, receipt.State);

        await using var query = fixture.Store.QuerySession();
        Assert.Equal(receipt.Id, Assert.Single(await query.Query<DurableJob>().ToListAsync()).Id);

        // A failed outbox insert rolls back the observation, history, and receipt.
        await fixture.ExecuteAsync($"""
            CREATE FUNCTION "{fixture.Schema}".reject_job() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'synthetic outbox failure'; END $$;
            CREATE TRIGGER reject_job BEFORE INSERT ON "{fixture.Schema}".mt_doc_durablejob
              FOR EACH ROW EXECUTE FUNCTION "{fixture.Schema}".reject_job();
            """);
        await Assert.ThrowsAnyAsync<Exception>(() => memory.SubmitAsync(Observation("rollback"), DateTimeOffset.UtcNow, default));
        var rolledBackId = AgentMemoryFactory.MemoryId("recovery", "rollback");
        Assert.Null(await memory.GetAsync(rolledBackId, default));
        Assert.Empty(await memory.GetHistoryAsync(rolledBackId, default));
        Assert.Equal(receipt.Id, Assert.Single(await query.Query<DurableJob>().ToListAsync()).Id);
        Assert.Single((await new AcceptedWorkRepository(fixture.Store).ReadBatchAsync("recovery", 100, 0, null, default)).Maintenance);
    }

    [PostgreSqlFact]
    public async Task First_accepted_review_wins_and_effect_receipt_and_history_are_atomic_and_idempotent()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (archive, candidates, _) = await fixture.SourceAsync();
        var candidate = candidates[0];
        var accepted = new AcceptedWorkRepository(fixture.Store);
        var requests = await Task.WhenAll(new[] { ReviewDecision.Accepted, ReviewDecision.Rejected }.Select(async decision =>
        {
            try { return await accepted.AcceptReviewAsync(archive.Id, candidate.Id, decision, " reviewer ", default); }
            catch (AcceptedWorkConflictException) { return null; }
        }));
        var winner = Assert.Single(requests, request => request is not null)!;
        Assert.Equal("reviewer", winner.Reviewer);
        var retry = await accepted.AcceptReviewAsync(archive.Id, candidate.Id, winner.Decision!.Value, "reviewer", default);
        Assert.Equal(winner.Generation, retry.Generation);
        Assert.Equal(winner.PayloadSha256, retry.PayloadSha256);
        Assert.Equal(ReviewDecision.Pending, (await new WorkbenchRepository(fixture.Store).GetCandidateAsync(candidate.Id, default))!.ReviewDecision);
        await Assert.ThrowsAsync<AcceptedWorkConflictException>(() => accepted.AcceptReviewAsync(
            archive.Id, candidate.Id, winner.Decision.Value, "different reviewer", default));

        var source = new WorkbenchRepository(fixture.Store);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => source.ReviewCandidateAsync(
            archive.Id, candidate.Id, winner.Decision.Value, winner.Reviewer!, default)));
        Assert.Single(results.Select(result => result.ReviewedAtUtc).Distinct());
        Assert.Equal(AcceptedWorkState.Applied, (await accepted.ReconcileReviewAsync(archive.Id, candidate.Id, default))!.State);
        await using var query = fixture.Store.QuerySession();
        var history = Assert.Single(await query.Query<ReviewHistory>().ToListAsync());
        Assert.Equal(winner.Reviewer, history.Reviewer);
        Assert.Equal(winner.Decision, history.Decision);
    }

    [PostgreSqlFact]
    public async Task Custom_budget_partial_phase_and_preledger_conflicts_preserve_exact_attempt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var memory = new AgentMemoryRepository(fixture.Store);
        var record = (await memory.SubmitAsync(Observation("custom"), DateTimeOffset.UtcNow, default)).Memory;
        var accepted = new AcceptedWorkRepository(fixture.Store);
        var request = await accepted.AcceptMaintenanceAsync(record.Id, "recovery", " custom-attempt ", 7, default);
        var planner = new MemoryMaintenancePlanner();
        var curator = await memory.RunMaintenanceAsync(new(request.CuratorRunId, "recovery", MaintenanceRole.Curator, 7, DateTimeOffset.UtcNow), planner, default);
        Assert.Equal(AcceptedWorkState.Pending, (await accepted.ReconcileMaintenanceAsync(request.Id, default))!.State);
        await Assert.ThrowsAsync<AcceptedWorkConflictException>(() => accepted.AcceptMaintenanceAsync(record.Id, "recovery", "custom-attempt", 8, default));
        using (var restarted = fixture.Reopen())
        {
            var repository = new AgentMemoryRepository(restarted);
            Assert.Equal(curator.CompletedAtUtc, (await repository.RunMaintenanceAsync(
                new(request.CuratorRunId, "recovery", MaintenanceRole.Curator, 7, DateTimeOffset.UtcNow), planner, default)).CompletedAtUtc);
            await repository.RunMaintenanceAsync(new(request.VerifierRunId, "recovery", MaintenanceRole.Verifier, 7, DateTimeOffset.UtcNow), planner, default);
            // No reconciliation call is required to make both effects and Applied durable together.
            await using var query = restarted.QuerySession();
            Assert.Equal(AcceptedWorkState.Applied, (await query.LoadAsync<AcceptedMaintenanceRequest>(request.Id))!.State);
        }
        Assert.Equal(2, (await memory.GetMaintenanceRunsAsync("recovery", default)).Count);
        Assert.Equal(7, (await accepted.AcceptMaintenanceAsync(record.Id, "recovery", "custom-attempt", 7, default)).MaxItems);

        var legacyAttempt = "pre-ledger";
        var runId = $"curator-{record.Id}-{MemoryMaintenanceAttempt.Key(legacyAttempt)}";
        await memory.RunMaintenanceAsync(new(runId, "recovery", MaintenanceRole.Curator, 3, DateTimeOffset.UtcNow), planner, default);
        await Assert.ThrowsAsync<AcceptedWorkConflictException>(() => accepted.AcceptMaintenanceAsync(record.Id, "recovery", legacyAttempt, 7, default));
        await memory.RunMaintenanceAsync(new($"verifier-{record.Id}-{MemoryMaintenanceAttempt.Key(legacyAttempt)}", "recovery", MaintenanceRole.Verifier, 3, DateTimeOffset.UtcNow), planner, default);
        await Assert.ThrowsAsync<AcceptedWorkConflictException>(() => accepted.AcceptMaintenanceAsync(record.Id, "recovery", legacyAttempt, 7, default));
        var matching = await accepted.AcceptMaintenanceAsync(record.Id, "recovery", legacyAttempt, 3, default);
        Assert.Equal(AcceptedWorkState.Applied, matching.State);
        await using var final = fixture.Store.QuerySession();
        Assert.Equal(3, (await final.LoadAsync<AcceptedMaintenanceRequest>(AcceptedMaintenanceRequest.RequestId(record.Id, legacyAttempt)))!.MaxItems);
    }

    [PostgreSqlFact]
    public async Task Final_legacy_review_requires_matching_history_before_adopting_applied_state()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (archive, candidates, _) = await fixture.SourceAsync();
        var source = new WorkbenchRepository(fixture.Store);
        var accepted = new AcceptedWorkRepository(fixture.Store);
        var candidate = candidates[0];
        await source.ReviewCandidateAsync(archive.Id, candidate.Id, ReviewDecision.Accepted, "reviewer", default);
        ReviewHistory history;
        await using (var session = fixture.Store.LightweightSession())
        {
            history = (await session.LoadAsync<ReviewHistory>(candidate.Id + ":review"))!;
            session.Delete(history);
            await session.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<AcceptedWorkConflictException>(() => accepted.AcceptReviewAsync(archive.Id, candidate.Id, ReviewDecision.Accepted, "reviewer", default));
        await using (var session = fixture.Store.LightweightSession())
        {
            session.Store(history with { Reviewer = "different reviewer" });
            await session.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<AcceptedWorkConflictException>(() => accepted.AcceptReviewAsync(archive.Id, candidate.Id, ReviewDecision.Accepted, "reviewer", default));
        await using (var session = fixture.Store.LightweightSession())
        {
            session.Store(history);
            await session.SaveChangesAsync();
        }
        Assert.Equal(AcceptedWorkState.Applied, (await accepted.AcceptReviewAsync(archive.Id, candidate.Id, ReviewDecision.Accepted, "reviewer", default)).State);
    }

    [PostgreSqlFact]
    public async Task Tombstone_scrubs_receipt_and_blocks_late_capture_extraction_application_and_reimport()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (archive, candidates, parsed) = await fixture.SourceAsync();
        var accepted = new AcceptedWorkRepository(fixture.Store);
        var source = new WorkbenchRepository(fixture.Store);
        var request = await accepted.AcceptReviewAsync(archive.Id, candidates[0].Id, ReviewDecision.Accepted, "sensitive reviewer", default);
        await source.SetReviewedAsync(archive.Id, default);
        var deletion = source.DeleteSourceAsync(archive.Id, archive.Sha256, $"ingest-v2-{archive.Id}", DateTimeOffset.UtcNow, default);
        var apply = source.ReviewCandidateAsync(archive.Id, candidates[0].Id, ReviewDecision.Accepted, "sensitive reviewer", default);
        try { await apply; } catch (SourcePreviouslyDeletedException) { }
        Assert.Equal(SourceDeletionOutcome.Deleted, (await deletion).Outcome);
        var obsolete = await accepted.ReconcileReviewAsync(archive.Id, candidates[0].Id, default);
        Assert.Equal(AcceptedWorkState.Obsolete, obsolete!.State);
        Assert.Null(obsolete.Reviewer);
        Assert.Null(obsolete.Decision);
        Assert.Equal(request.PayloadSha256, obsolete.PayloadSha256);
        await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => accepted.AcceptReviewAsync(archive.Id, candidates[0].Id, ReviewDecision.Accepted, "reviewer", default));
        await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => source.StoreCandidatesAsync(archive.Id, parsed, candidates, default));
        await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => source.SetProcessingAsync(archive.Id, default));
        await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => source.SetFailedAsync(archive.Id, "late failure", default));
        await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => source.SetReviewedAsync(archive.Id, default));
        await Assert.ThrowsAsync<SourcePreviouslyDeletedException>(() => source.ArchiveAsync(archive, default));
        Assert.Empty(await source.GetCandidatesAsync(archive.Id, default));
        await using var query = fixture.Store.QuerySession();
        Assert.Empty(await query.Query<ReviewHistory>().ToListAsync());
    }

    [PostgreSqlFact]
    public async Task Mixed_requests_have_one_monotonic_cutoff_and_late_ingress_is_excluded()
    {
        await using var fixture = await Fixture.CreateAsync();
        var accepted = new AcceptedWorkRepository(fixture.Store);
        var (archive, candidates, _) = await fixture.SourceAsync();
        var review = await accepted.AcceptReviewAsync(archive.Id, candidates[0].Id, ReviewDecision.Accepted, "reviewer", default);
        var memory = (await new AgentMemoryRepository(fixture.Store).SubmitAsync(Observation("page"), DateTimeOffset.UtcNow, default)).Memory;
        var first = await accepted.ReadBatchAsync("recovery", 1, 0, null, default);
        Assert.True(review.Generation < Assert.Single(first.Maintenance).Generation);
        var cutoff = first.CutoffGeneration;
        var late = await accepted.AcceptMaintenanceAsync(memory.Id, "recovery", "late", 7, default);
        var next = await accepted.ReadBatchAsync("recovery", 1, review.Generation, cutoff, default);
        Assert.Empty(next.Reviews);
        Assert.Equal("submission", Assert.Single(next.Maintenance).AttemptId);
        Assert.True(late.Generation > next.CutoffGeneration);
        Assert.True(next.StartGeneration > next.CutoffGeneration);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => accepted.ReadBatchAsync("recovery", 101, 0, null, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => accepted.ReadBatchAsync("recovery", 1, 0, late.Generation + 1, default));
    }

    private static AgentMemorySubmission Observation(string id) => new()
    {
        SubmissionId = id,
        Project = "recovery",
        Kind = AgentMemoryKind.Observation,
        SubmittedBy = "synthetic-agent",
        Text = "Synthetic offline rationale " + id,
        Evidence = new MemoryEvidence { SourceType = "synthetic", SourceId = "synthetic-source", Locator = "record/1" }
    };

    private sealed class Fixture(string connectionString, string schema, IDocumentStore store) : IAsyncDisposable
    {
        public string Schema => schema;
        public IDocumentStore Store => store;
        public static async Task<Fixture> CreateAsync()
        {
            var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
            var schema = "mwb_accepted_" + Guid.NewGuid().ToString("N");
            var fixture = new Fixture(connection, schema, Open(connection, schema));
            await fixture.Store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            return fixture;
        }
        public IDocumentStore Reopen() => Open(connectionString, schema);
        private static IDocumentStore Open(string connection, string schema) => DocumentStore.For(options =>
        {
            options.Connection(connection);
            options.DatabaseSchemaName = schema;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
            options.Schema.For<KnowledgeCandidate>().UseOptimisticConcurrency(true);
            options.Schema.For<AcceptedReviewRequest>();
            options.Schema.For<AcceptedMaintenanceRequest>();
            options.Schema.For<AcceptedWorkGeneration>();
            options.Schema.For<MemoryMaintenanceRun>();
            options.Schema.For<MemoryHistoryEntry>();
        });
        public async Task<(SourceArchive Archive, IReadOnlyList<KnowledgeCandidate> Candidates, SourceSession Parsed)> SourceAsync()
        {
            var bytes = Encoding.UTF8.GetBytes("""
                {"format":"memory-workbench-synthetic-session-v1","synthetic":true,"source_id":"recovery-source","project":"recovery","records":[{"id":"r1","sequence":1,"actor":"agent","kind":"claim","text":"Synthetic source rationale."}]}
                """);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var archive = new SourceArchive { Id = hash, Sha256 = hash, FileName = "synthetic.json", ContentType = "application/json", OriginalBytes = bytes, ArchivedAtUtc = DateTimeOffset.UtcNow };
            var repository = new WorkbenchRepository(Store);
            await repository.ArchiveAsync(archive, default);
            var parsed = new SessionFixtureParser().Parse(bytes);
            var candidates = new FixtureCandidateExtractor().Extract(parsed, archive.Id);
            await repository.StoreCandidatesAsync(archive.Id, parsed, candidates, default);
            return (archive, candidates, parsed);
        }
        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
        public async ValueTask DisposeAsync()
        {
            store.Dispose();
            await ExecuteAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
    }
}
