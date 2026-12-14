using Marten;
using MemoryWorkbench.Api.Jobs;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    [PostgreSqlFact]
    public async Task Legacy_curator_selection_splits_without_losing_pending_tags_or_accepting_cross_role_advice()
    {
        if (!OperatingSystem.IsLinux()) return;
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            using var fixture = new RepositoryVerifierTests.RepositoryFixture();
            var existing = Observation("mixed", "existing", DateTimeOffset.UnixEpoch);
            var pending = Observation("mixed", "pending", DateTimeOffset.UtcNow) with
            {
                Lifecycle = MemoryLifecycle.Pending, Text = "Backups are no longer running."
            };
            var another = Observation("mixed", "another", DateTimeOffset.UtcNow) with
            {
                Lifecycle = MemoryLifecycle.Pending, Text = "The backup owner changed."
            };
            var executable = fixture.WriteCli($$$"""
                prompt=$(cat)
                case "$*" in
                  *--model=gpt-6-luna*)
                    case "$prompt" in *"{{{existing.Id}}}"*) exit 1 ;; esac
                    echo '{"assessments":[],"tagProposals":[{"memoryId":"{{{pending.Id}}}","tags":["backup"],"rationale":"Subject"},{"memoryId":"{{{another.Id}}}","tags":["owner"],"rationale":"Subject"}]}' ;;
                  *--model=gpt-6.2-sol*)
                    echo '{"assessments":[{"pendingMemoryId":"{{{pending.Id}}}","relation":"Contradicts","targetMemoryId":"{{{existing.Id}}}","rationale":"Changed"}],"tagProposals":[{"memoryId":"{{{pending.Id}}}","tags":["wrong"],"rationale":"Ignore"}]}' ;;
                esac
                """);
            await using var standalone = new StandaloneApp();
            await using var app = WithProviderSettings(standalone, connectionString).WithWebHostBuilder(builder => builder
                .UseSetting("SemanticCurator:Enabled", "true")
                .UseSetting("SemanticCurator:AllowedProviders", "codex")
                .UseSetting("SemanticCurator:Executables:codex", executable));
            using var scope = app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(existing);
                seed.Insert(pending);
                seed.Insert(new ProviderPreference("curator", "codex", "gpt-6.2-sol", null, null));
                await seed.SaveChangesAsync();
            }
            var settings = scope.ServiceProvider.GetRequiredService<ProviderSettings>();
            Assert.NotNull(await settings.CuratorAsync(default, tags: true));
            Assert.True(await settings.SaveAsync("tags", new("codex", "gpt-6-luna"), default));
            await scope.ServiceProvider.GetRequiredService<MemoryMaintenanceExecutor>()
                .RunAsync("mixed-run", "mixed", MaintenanceRole.Curator, 10, null, default);
            await using (var seed = store.LightweightSession())
            {
                seed.Insert(another);
                seed.Insert(new ProviderPreference("assessment", "codex", "removed", null, null));
                await seed.SaveChangesAsync();
            }
            Assert.Null(await settings.CuratorAsync(default));
            await scope.ServiceProvider.GetRequiredService<MemoryMaintenanceExecutor>()
                .RunAsync("stale-assessment", "mixed", MaintenanceRole.Curator, 10, null, default);
            await using var query = store.QuerySession();
            var result = await query.LoadAsync<AgentMemoryRecord>(pending.Id);
            Assert.Equal(MemoryLifecycle.Disputed, result!.Lifecycle);
            Assert.Equal(["backup"], result.Tags);
            Assert.Equal(["owner"], (await query.LoadAsync<AgentMemoryRecord>(another.Id))!.Tags);
            Assert.Equal("gpt-6.2-sol", (await query.LoadAsync<ProviderPreference>("curator"))!.Model);
        });
    }
}
