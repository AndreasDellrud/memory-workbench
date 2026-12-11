using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed partial class OwnerScopePersistenceTests
{
    [PostgreSqlFact]
    public async Task Originally_untagged_submission_can_be_replayed_after_backfill_and_merge()
    {
        var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_merge_replay_{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = timeout.Token;
        try
        {
            using var store = OpenStore(connection, schema);
            var repository = new AgentMemoryRepository(store);
            var now = DateTimeOffset.UtcNow;
            const string scope = "Project";
            var submission = Observation("untagged", scope, "Synthetic database observation") with { Tags = [] };
            var (original, _, _) = await repository.SubmitAsync(submission, now, cancellationToken);
            await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curate", scope, MaintenanceRole.Curator, 1, now),
                new MemoryMaintenancePlanner(), cancellationToken);

            var backfill = await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("backfill", scope, MaintenanceRole.TagBackfill, 1, now.AddMinutes(1)),
                new MemoryMaintenancePlanner(),
                [],
                cancellationToken,
                tagProposals: [new SemanticCuratorTagProposal(original.Id, ["old"], "Database tag.", "test-advisor")]);
            Assert.Equal(1, backfill.ChangedItems);
            Assert.Equal(1, await repository.MergeTagsAsync(new MemoryTagMerge(scope, "old", "new"),
                now.AddMinutes(2), cancellationToken));

            var (replayed, created, _) = await repository.SubmitAsync(submission, now.AddMinutes(3), cancellationToken);
            Assert.False(created);
            Assert.Equal(original.Id, replayed.Id);
            Assert.Equal(new[] { "new" }, replayed.Tags);
            var audit = Assert.Single(await repository.GetHistoryAsync(original.Id, cancellationToken),
                entry => entry.Transition == "MergedTags");
            Assert.Empty(Assert.IsType<string[]>(audit.OriginalSubmissionTags));
            await Assert.ThrowsAsync<MemorySubmissionConflictException>(() => repository.SubmitAsync(
                submission with { Tags = ["new"] }, now.AddMinutes(3), cancellationToken));
        }
        finally
        {
            await DropSchemaAsync(connection, schema);
        }
    }

    [PostgreSqlFact]
    public async Task Tag_merge_rolls_back_all_updates_when_an_audit_cannot_be_written()
    {
        var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_merge_rollback_{Guid.NewGuid():N}";
        try
        {
            using var store = OpenStore(connection, schema);
            var repository = new AgentMemoryRepository(store);
            var now = DateTimeOffset.UtcNow;
            const string scope = "Project";
            var first = AgentMemoryFactory.Create(Observation("first", scope, "First observation") with { Tags = ["old"] }, now)
                with { Lifecycle = MemoryLifecycle.Active };
            var second = first with { Id = "blocked-audit", Lifecycle = MemoryLifecycle.Disputed };
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(first, second);
                await seed.SaveChangesAsync();
            }

            Assert.Empty(await repository.GetHistoryAsync(second.Id, default));
            await using var database = new NpgsqlConnection(connection);
            await database.OpenAsync();
            await using var rejectAudit = new NpgsqlCommand($"""
                alter table "{schema}".mt_doc_memoryhistoryentry add constraint reject_merge_audit
                check (data ->> 'MemoryId' <> 'blocked-audit' or data ->> 'Transition' <> 'MergedTags')
                """, database);
            await rejectAudit.ExecuteNonQueryAsync();

            var error = await Assert.ThrowsAnyAsync<Exception>(() =>
                repository.MergeTagsAsync(new MemoryTagMerge(scope, "old", "new"), now, default));
            Assert.Contains("reject_merge_audit", error.ToString());
            foreach (var record in new[] { first, second })
            {
                Assert.Equal(record.Tags, (await repository.GetAsync(record.Id, default))!.Tags);
                Assert.Empty(await repository.GetHistoryAsync(record.Id, default));
            }
        }
        finally
        {
            await DropSchemaAsync(connection, schema);
        }
    }

    [PostgreSqlFact]
    public async Task Concurrent_tag_merges_audit_each_eligible_record_once_and_preserve_other_fields()
    {
        var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_merge_{Guid.NewGuid():N}";
        try
        {
            using var store = OpenStore(connection, schema);
            var repository = new AgentMemoryRepository(store);
            var now = DateTimeOffset.UtcNow;
            const string scope = "owner:Ada";
            var submission = Observation("active", scope, "Exact text") with { Tags = ["keep", "new", "old"] };
            var active = AgentMemoryFactory.Create(submission, now) with
            {
                Lifecycle = MemoryLifecycle.Active,
                Verification = MemoryVerification.Supported,
                LastVerifierRunId = "verifier-run",
                ValidUntilUtc = now.AddDays(1)
            };
            var disputed = active with
            {
                Id = "disputed",
                Lifecycle = MemoryLifecycle.Disputed,
                Verification = MemoryVerification.Contested,
                Tags = ["old", "z"]
            };
            AgentMemoryRecord[] unchanged =
            [
                active with { Id = "pending", Lifecycle = MemoryLifecycle.Pending },
                active with { Id = "stale", Lifecycle = MemoryLifecycle.Stale },
                active with { Id = "excluded", Lifecycle = MemoryLifecycle.Excluded },
                active with { Id = "superseded", Lifecycle = MemoryLifecycle.Superseded },
                active with { Id = "duplicate", Lifecycle = MemoryLifecycle.Duplicate },
                active with { Id = "other-owner", Project = "owner:ada" },
                active with { Id = "project", Project = "Ada" },
                active with { Id = "correction", Kind = AgentMemoryKind.Correction, Authority = MemoryAuthority.OwnerCorrection },
                active with { Id = "target-only", Tags = ["new"] },
                active with { Id = "untagged", Tags = [] }
            ];

            await using (var seed = store.LightweightSession())
            {
                seed.Insert([active, disputed, .. unchanged]);
                await seed.SaveChangesAsync();
            }

            var merge = new MemoryTagMerge(scope, " OLD ", " NEW ", " Consolidate synonyms. ");
            var counts = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => repository.MergeTagsAsync(merge, now.AddMinutes(1), default)));
            Assert.Equal(new[] { 0, 0, 0, 2 }, counts.Order());

            await AssertMergedAsync(active, ["keep", "new"]);
            await AssertMergedAsync(disputed, ["new", "z"]);
            foreach (var record in unchanged)
            {
                var retained = (await repository.GetAsync(record.Id, default))!;
                Assert.Equal(record.Tags, retained.Tags);
                Assert.Equal(record, retained with { Tags = record.Tags });
                Assert.Empty(await repository.GetHistoryAsync(record.Id, default));
            }

            // A second rename must retain the original submission identity.
            Assert.Equal(3, await repository.MergeTagsAsync(new MemoryTagMerge(scope, "new", "final"),
                now.AddMinutes(2), default));
            Assert.Contains(await repository.GetHistoryAsync(active.Id, default),
                entry => entry.Reason == "Merged tag 'new' into 'final'.");

            var (memory, created, _) = await repository.SubmitAsync(
                submission with { ValidUntilUtc = active.ValidUntilUtc }, now.AddMinutes(3), default);
            Assert.False(created);
            Assert.Equal(active.Id, memory.Id);
            Assert.Equal(new[] { "final", "keep" }, memory.Tags);
            await Assert.ThrowsAsync<MemorySubmissionConflictException>(() => repository.SubmitAsync(
                submission with { Tags = ["final", "keep"], ValidUntilUtc = active.ValidUntilUtc }, now, default));

            async Task AssertMergedAsync(AgentMemoryRecord before, string[] tags)
            {
                var updated = (await repository.GetAsync(before.Id, default))!;
                Assert.Equal(tags, updated.Tags);
                Assert.Equal(before, updated with { Tags = before.Tags });
                var audit = Assert.Single(await repository.GetHistoryAsync(before.Id, default));
                Assert.Equal("MergedTags", audit.Transition);
                Assert.Equal("local-operator", audit.Actor);
                Assert.Equal("Merged tag 'old' into 'new'. Consolidate synonyms.", audit.Reason);
                Assert.Equal(before.Lifecycle, audit.Lifecycle);
                Assert.Equal(before.Verification, audit.Verification);
            }
        }
        finally
        {
            await DropSchemaAsync(connection, schema);
        }
    }
}
