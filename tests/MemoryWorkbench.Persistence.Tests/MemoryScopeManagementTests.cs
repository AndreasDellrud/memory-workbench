using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed partial class OwnerScopePersistenceTests
{
    [PostgreSqlFact]
    public async Task Concurrent_moves_commit_once_and_round_trip_and_retirement_preserve_history()
    {
        var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_scope_move_{Guid.NewGuid():N}";
        try
        {
            using var store = OpenStore(connection, schema);
            var repository = new AgentMemoryRepository(store);
            var now = DateTimeOffset.UtcNow;
            const string project = "Team/Service";
            const string owner = "owner:Ada";
            var submitted = await repository.SubmitAsync(Observation("origin", project, "Service behavior"), now, default);
            var source = submitted.Memory;
            await repository.RunMaintenanceAsync(new MemoryMaintenanceCommand("origin-curator", project, MaintenanceRole.Curator, 10, now),
                new MemoryMaintenancePlanner(), default);
            var move = MemoryScopeChange.Move(project, null, owner, null, "Wrong project scope.");
            await Assert.ThrowsAsync<MemoryScopeConflictException>(() => repository.ChangeScopeAsync(source.Id,
                MemoryScopeChange.Move("team/Service", null, owner, null, "Wrong project scope."), now, default));

            var moves = await Task.WhenAll(Enumerable.Range(0, 4)
                .Select(_ => repository.ChangeScopeAsync(source.Id, move, now, default)));
            var audit = moves[0];
            Assert.All(moves, result => Assert.Equal(audit, result));
            Assert.Equal(owner, audit.LinkedScope);
            Assert.Equal(MemoryLifecycle.Superseded, audit.Lifecycle);
            Assert.Equal(MemoryLifecycle.Superseded, (await repository.GetAsync(source.Id, default))!.Lifecycle);
            var target = Assert.Single(await repository.GetForProjectAsync(owner, default));
            Assert.Equal(audit.LinkedMemoryId, target.Id);
            Assert.Equal(MemoryLifecycle.Active, target.Lifecycle);
            Assert.Equal(source.Evidence, target.Evidence);
            Assert.Equal(source.SubmittedAtUtc, target.SubmittedAtUtc);
            var backlink = Assert.Single(await repository.GetHistoryAsync(target.Id, default));
            Assert.Equal(source.Id, backlink.LinkedMemoryId);
            Assert.Equal(project, backlink.LinkedScope);
            var sourceHistory = await repository.GetHistoryAsync(source.Id, default);
            Assert.Contains(sourceHistory, entry => entry.Transition == "Submitted");
            Assert.Single(sourceHistory, entry => entry.Transition == "MovedScope");
            await Assert.ThrowsAsync<MemoryScopeChangeConflictException>(() => repository.ChangeScopeAsync(source.Id,
                MemoryScopeChange.Move(project, null, "Other", null, move.Reason), now, default));

            var returnAudit = await repository.ChangeScopeAsync(target.Id,
                MemoryScopeChange.Move(owner, null, project, null, "Return to project."), now.AddSeconds(1), default);
            Assert.NotEqual(source.Id, returnAudit.LinkedMemoryId);
            Assert.Equal(audit, await repository.ChangeScopeAsync(source.Id, move, now.AddMinutes(1), default));
            var retire = MemoryScopeChange.Retire(project, null, "Obsolete after review.");
            var retirement = await repository.ChangeScopeAsync(returnAudit.LinkedMemoryId!, retire, now.AddSeconds(2), default);
            Assert.Equal(retirement, await repository.ChangeScopeAsync(retirement.MemoryId, retire, now.AddMinutes(1), default));
            Assert.Equal(MemoryLifecycle.Excluded, retirement.Lifecycle);
            Assert.Equal(retire.Reason, retirement.Reason);
            Assert.Null(retirement.LinkedMemoryId);
            Assert.DoesNotContain(await repository.GetForProjectAsync(project, default), record => record.Lifecycle == MemoryLifecycle.Active);
            await Assert.ThrowsAsync<MemoryScopeChangeConflictException>(() => repository.ChangeScopeAsync(retirement.MemoryId,
                MemoryScopeChange.Retire(project, null, "Different reason."), now, default));
        }
        finally
        {
            await DropSchemaAsync(connection, schema);
        }
    }

    [PostgreSqlFact]
    public async Task Exact_provenance_links_an_existing_target_and_a_failed_audit_rolls_back_the_source()
    {
        var connection = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schema = $"mwb_scope_link_{Guid.NewGuid():N}";
        try
        {
            using var store = OpenStore(connection, schema);
            var repository = new AgentMemoryRepository(store);
            var now = DateTimeOffset.UtcNow;
            const string targetScope = "Service";
            var submission = Observation("same-origin", "Team/Service", "Exact text");
            var source = AgentMemoryFactory.Create(submission, now) with { Lifecycle = MemoryLifecycle.Active };
            var otherSource = source with { Project = "Other/Service", Id = "other-source" };
            var target = AgentMemoryFactory.Create(submission with { Project = targetScope }, now.AddSeconds(1)) with
            {
                Lifecycle = MemoryLifecycle.Active
            };
            var similar = target with { Id = "earlier-similar", Evidence = target.Evidence with { Locator = "different-turn" } };
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(source, otherSource, target, similar);
                seed.Insert(new MemoryHistoryEntry
                {
                    Id = $"{target.Id}:moved-from:{otherSource.Id}",
                    MemoryId = target.Id,
                    Actor = "test",
                    Transition = "ConflictingFixture",
                    Reason = "Force audit insert failure.",
                    AtUtc = now,
                    Lifecycle = target.Lifecycle,
                    Verification = target.Verification
                });
                await seed.SaveChangesAsync();
            }

            var audit = await repository.ChangeScopeAsync(source.Id,
                MemoryScopeChange.Move(source.Project, null, targetScope, null, "Consolidate exact provenance."), now, default);
            Assert.Equal(target.Id, audit.LinkedMemoryId);
            Assert.Equal(2, (await repository.GetForProjectAsync(targetScope, default)).Count);
            Assert.Equal(target, await repository.GetAsync(target.Id, default));

            await Assert.ThrowsAsync<DocumentAlreadyExistsException>(() => repository.ChangeScopeAsync(otherSource.Id,
                MemoryScopeChange.Move(otherSource.Project, null, targetScope, null, "Consolidate exact provenance."), now, default));
            Assert.Equal(MemoryLifecycle.Active, (await repository.GetAsync(otherSource.Id, default))!.Lifecycle);
            Assert.Empty(await repository.GetHistoryAsync(otherSource.Id, default));
        }
        finally
        {
            await DropSchemaAsync(connection, schema);
        }
    }
}
