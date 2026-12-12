using JasperFx;
using Marten;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed class DiscussionLifecycleTests
{
    [PostgreSqlFact]
    public async Task Legacy_documents_without_lifecycle_fields_support_operator_controls()
    {
        await WithRepositoryAsync(async (repository, dataSource, schema) =>
        {
            var original = SyntheticSubmission();
            await repository.SubmitAsync(original, ["source-a"], default);
            await using var stripLifecycleFields = dataSource.CreateCommand($"""
                update "{schema}".mt_doc_discussionthreadhead set data = data - 'IsRetired';
                update "{schema}".mt_doc_discussionrevision set data = data - 'CorrectedByOperator';
                """);
            Assert.Equal(2, await stripLifecycleFields.ExecuteNonQueryAsync());

            var inspection = await repository.InspectAsync(original.Project, original.ThreadId, default);
            Assert.NotNull(inspection);
            Assert.False(inspection.IsRetired);
            Assert.False(inspection.CurrentRevision.CorrectedByOperator);
            Assert.Single(await repository.RecallAsync(original.Project, "workflow", 3, default));
            var correction = await repository.CorrectAsync(original.Project, original.ThreadId, 1, "correction",
                "Corrected workflow synthesis.", default);
            Assert.Equal(2, correction?.Revision);
            Assert.True(await repository.RetireAsync(original.Project, original.ThreadId, 2, default));
            Assert.True(await repository.ForgetAsync(original.Project, original.ThreadId, 2, true, default));
            Assert.Empty(await repository.GetHistoryAsync(original.Project, original.ThreadId, default));
        });
    }

    [PostgreSqlFact]
    public async Task Correction_preserves_provenance_and_distinguishes_producer_replays_from_operator_replays()
    {
        await WithRepositoryAsync(async repository =>
        {
            var original = SyntheticSubmission();
            var originalReceipt = await repository.SubmitAsync(original, ["source-a"], default);
            var switched = original with { ExpectedRevision = 1, SubmissionId = "second", SourceId = "source-b" };
            await repository.SubmitAsync(switched, ["source-a", "source-b"], default);

            var correctedReceipt = await repository.CorrectAsync(
                original.Project, original.ThreadId, 2, "correction", "Revised synthesis.", default);
            Assert.NotNull(correctedReceipt);
            Assert.Equal(correctedReceipt, await repository.CorrectAsync(
                original.Project, original.ThreadId, 2, "correction", "Revised synthesis.", default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() => repository.CorrectAsync(
                original.Project, original.ThreadId, 2, "correction", "Different synthesis.", default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() => repository.SubmitAsync(switched with
            {
                ExpectedRevision = 2,
                SubmissionId = "correction",
                Summary = "Revised synthesis."
            }, ["source-b"], default));

            var inspection = await repository.InspectAsync(original.Project, original.ThreadId, default);
            Assert.NotNull(inspection);
            Assert.Equal(new[] { 1, 2 }, inspection.HistoricalRevisions.Select(revision => revision.Revision));
            Assert.Equal(3, inspection.CurrentRevision.Revision);
            Assert.Equal(switched.SourceId, inspection.CurrentRevision.SourceId);
            Assert.Equal(switched.Locator, inspection.CurrentRevision.Locator);
            Assert.Equal(switched.SubmittedBy, inspection.CurrentRevision.SubmittedBy);
            Assert.True(inspection.CurrentRevision.CorrectedByOperator);
            Assert.Equal(originalReceipt, await repository.SubmitAsync(original, ["source-a"], default));
            await Assert.ThrowsAsync<DiscussionRevisionAccessException>(() =>
                repository.SubmitAsync(original, ["source-b"], default));

            Assert.Equal(4, (await repository.SubmitAsync(switched with
            {
                ExpectedRevision = 3,
                SubmissionId = "fourth"
            }, ["source-b"], default)).Revision);
        });
    }

    [PostgreSqlFact]
    public async Task Forget_binds_to_inspected_state_and_rejects_delayed_writes_and_receipt_reuse()
    {
        await WithRepositoryAsync(async repository =>
        {
            var original = SyntheticSubmission();
            var receipt = await repository.SubmitAsync(original, ["source-a"], default);
            var successor = original with { ExpectedRevision = 1, SubmissionId = "next" };
            await repository.SubmitAsync(successor, ["source-a"], default);
            var pending = successor with { ExpectedRevision = 2, SubmissionId = "pending" };

            Assert.True(await repository.RetireAsync(original.Project, original.ThreadId, 2, default));
            Assert.True((await repository.InspectAsync(original.Project, original.ThreadId, default))!.IsRetired);
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() =>
                repository.ForgetAsync(original.Project, original.ThreadId, 2, false, default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() =>
                repository.SubmitAsync(pending, ["source-a"], default));
            Assert.Equal(receipt, await repository.SubmitAsync(original, ["source-a"], default));

            Assert.True(await repository.ForgetAsync(original.Project, original.ThreadId, 2, true, default));
            Assert.Null(await repository.InspectAsync(original.Project, original.ThreadId, default));
            Assert.Empty(await repository.GetHistoryAsync(original.Project, original.ThreadId, default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() =>
                repository.SubmitAsync(pending, ["source-a"], default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() =>
                repository.SubmitAsync(original, ["source-a"], default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() =>
                repository.SubmitAsync(original with { SubmissionId = "fresh" }, ["source-a"], default));
            await Assert.ThrowsAsync<DiscussionRevisionConflictException>(() =>
                repository.SubmitAsync(original with { ThreadId = "other" }, ["source-a"], default));
            Assert.Equal(1, (await repository.SubmitAsync(original with { Project = "Synthetic/Other" },
                ["source-a"], default)).Revision);
        });
    }

    [PostgreSqlFact]
    public async Task Recall_publication_discards_stale_results_and_holds_off_retirement_during_write()
    {
        await WithRepositoryAsync(async repository =>
        {
            var original = SyntheticSubmission();
            await repository.SubmitAsync(original, ["source-a"], default);
            var originalCandidates = await repository.RecallAsync(original.Project, "workflow", 3, default);
            Assert.Single(originalCandidates);
            await repository.CorrectAsync(original.Project, original.ThreadId, 1, "correction",
                "Corrected workflow synthesis.", default);
            await repository.WithCurrentRecallAsync(original.Project, originalCandidates, (current, _) =>
            {
                Assert.Empty(current);
                return Task.CompletedTask;
            }, default);

            var candidates = await repository.RecallAsync(original.Project, "workflow", 3, default);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var publication = repository.WithCurrentRecallAsync(original.Project, candidates, async (current, _) =>
            {
                Assert.Equal(2, Assert.Single(current).Revision);
                entered.SetResult();
                await release.Task;
            }, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var retirement = repository.RetireAsync(original.Project, original.ThreadId, 2, default);
            try
            {
                await Assert.ThrowsAsync<TimeoutException>(() => retirement.WaitAsync(TimeSpan.FromMilliseconds(250)));
            }
            finally
            {
                release.SetResult();
                await publication;
            }
            Assert.True(await retirement);
            await repository.WithCurrentRecallAsync(original.Project, candidates, (current, _) =>
            {
                Assert.Empty(current);
                return Task.CompletedTask;
            }, default);
        });
    }

    private static DiscussionRevisionSubmission SyntheticSubmission() =>
        new("Synthetic/Discussions", "workflow", 0, "first", "Provisional workflow synthesis.",
            "source-a", "turn/1", "fixture-writer");

    private static Task WithRepositoryAsync(Func<DiscussionRepository, Task> test) =>
        WithRepositoryAsync((repository, _, _) => test(repository));

    private static async Task WithRepositoryAsync(Func<DiscussionRepository, NpgsqlDataSource, string, Task> test)
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_discussion_lifecycle_{Guid.NewGuid():N}";
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        try
        {
            using var store = DocumentStore.For(options =>
            {
                options.Connection(connectionString);
                options.DatabaseSchemaName = schema;
                options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            });
            await test(new DiscussionRepository(store, dataSource), dataSource, schema);
        }
        finally
        {
            await using var command = dataSource.CreateCommand($"drop schema if exists \"{schema}\" cascade");
            await command.ExecuteNonQueryAsync();
        }
    }
}
