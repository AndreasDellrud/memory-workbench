using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed partial class OwnerScopePersistenceTests
{
    [PostgreSqlFact]
    public async Task Tag_backfill_replay_after_commit_preserves_the_run_tags_and_single_audit()
    {
        var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_backfill_replay_{Guid.NewGuid():N}";
        const string scope = "owner:Ada";
        var now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var selected = AgentMemoryFactory.Create(
            Observation("selected", scope, "Synthetic PostgreSQL observation", MemoryScopeKind.Owner), now) with
        {
            Lifecycle = MemoryLifecycle.Disputed,
            Verification = MemoryVerification.Contested,
            LastCuratorRunId = "earlier-curator",
            LastVerifierRunId = "earlier-verifier"
        };
        var next = selected with { Id = "next", SubmissionId = "next", SubmittedAtUtc = now.AddSeconds(1) };
        var tagged = selected with { Id = "already-tagged", SubmissionId = "already-tagged", Tags = ["manual"], SubmittedAtUtc = now.AddSeconds(-1) };
        var correction = AgentMemoryFactory.CreateOwnerCorrection(
            new OwnerMemoryCorrection("owner-correction", "earlier-memory", scope, "Synthetic owner correction",
                "Ada", "Corrected by the owner.", selected.Evidence), now.AddSeconds(-2));
        var foreign = selected with { Id = "other-scope", Project = "owner:ada", SubmittedAtUtc = now.AddSeconds(-3) };
        var proposals = new[] { selected, next, tagged, correction, foreign }.Select(record =>
            new SemanticCuratorTagProposal(record.Id, ["PostgreSQL", "postgresql", "bad tag"],
                "Synthetic database classification.", "test-advisor")).ToArray();

        try
        {
            string runId;
            MemoryMaintenanceRun? committed = null;
            using (var store = OpenStore(connection, schema))
            {
                await using (var seed = store.LightweightSession())
                {
                    seed.Insert(selected, next, tagged, correction, foreign);
                    await seed.SaveChangesAsync();
                }

                var queue = new DurableJobQueue(store);
                runId = await queue.EnqueueTagBackfillAsync(scope, 1, default);
                var interruption = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    queue.ProcessNextAsync(async (job, cancellationToken) =>
                    {
                        committed = await ApplyBackfillAsync(store, job, now, proposals, cancellationToken);
                        throw new InvalidOperationException("Interrupted before acknowledging the job.");
                    }, default));
                Assert.Equal("Interrupted before acknowledging the job.", interruption.Message);
            }

            using var restarted = OpenStore(connection, schema);
            var repository = new AgentMemoryRepository(restarted);
            var run = Assert.IsType<MemoryMaintenanceRun>(committed);
            Assert.Equal(runId, run.Id);
            Assert.Equal(MaintenanceRole.TagBackfill, run.Role);
            Assert.Equal(scope, run.Project);
            Assert.Equal(2, run.EligibleItems);
            Assert.Equal(1, run.ExaminedItems);
            Assert.Equal(1, run.ChangedItems);
            Assert.True(run.BudgetExhausted);
            Assert.Equal(run, await repository.GetMaintenanceRunAsync(runId, default));

            var restartedQueue = new DurableJobQueue(restarted);
            Assert.True(await restartedQueue.ProcessNextAsync(async (job, cancellationToken) =>
            {
                Assert.Equal(runId, job.Id);
                Assert.Equal(run, await ApplyBackfillAsync(restarted, job, now.AddMinutes(1), proposals, cancellationToken));
                return true;
            }, default));

            await using var query = restarted.QuerySession();
            Assert.Null(await query.LoadAsync<DurableJob>(runId));
            Assert.Equal(run, Assert.Single(await repository.GetMaintenanceRunsAsync(scope, default)));
            var changed = Assert.IsType<AgentMemoryRecord>(await repository.GetAsync(selected.Id, default));
            Assert.Equal(new[] { "postgresql" }, changed.Tags);
            Assert.Equal(selected with { Tags = changed.Tags }, changed);
            var audit = Assert.Single(await repository.GetHistoryAsync(selected.Id, default));
            Assert.Equal(runId, audit.RunId);
            Assert.Equal(nameof(MaintenanceRole.TagBackfill), audit.Transition);
            Assert.Equal("test-advisor", audit.Actor);
            Assert.Equal(changed.Tags, audit.AddedTags);
            Assert.Equal(selected.Lifecycle, audit.Lifecycle);
            Assert.Equal(selected.Verification, audit.Verification);
            Assert.Contains("test-advisor", audit.Reason);
            Assert.Contains("Synthetic database classification.", audit.Reason);

            foreach (var original in new[] { next, tagged, correction, foreign })
            {
                var stored = Assert.IsType<AgentMemoryRecord>(await repository.GetAsync(original.Id, default));
                Assert.Equal(original.Tags, stored.Tags);
                Assert.Equal(original with { Tags = stored.Tags }, stored);
                Assert.Empty(await repository.GetHistoryAsync(original.Id, default));
            }
        }
        finally
        {
            await DropSchemaAsync(connection, schema);
        }
    }

    private static Task<MemoryMaintenanceRun> ApplyBackfillAsync(
        IDocumentStore store,
        DurableJob job,
        DateTimeOffset startedAt,
        IReadOnlyList<SemanticCuratorTagProposal> proposals,
        CancellationToken cancellationToken) =>
        new AgentMemoryRepository(store).RunMaintenanceAsync(
            new MemoryMaintenanceCommand(job.Id, job.TargetId, MaintenanceRole.TagBackfill, job.MaxItems!.Value, startedAt),
            new MemoryMaintenancePlanner(),
            [],
            cancellationToken,
            tagProposals: proposals);
}
