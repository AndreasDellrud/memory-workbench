using System.Text.Json;
using Marten;
using MemoryWorkbench.Api.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MemoryWorkbench.Api.Tests;

public sealed partial class CompanionAccessTests
{
    private sealed class ClaudeSettingsFactAttribute : FactAttribute
    {
        public ClaudeSettingsFactAttribute() => Skip = ClaudeAdvisorTests.SandboxSkip ?? new PostgreSqlFactAttribute().Skip;
    }

    [ClaudeSettingsFact]
    public async Task Claude_choices_are_role_local_unverified_and_rechecked_without_probing()
    {
        await WithVerificationDatabaseAsync(async connectionString =>
        {
            await using var standalone = new StandaloneApp();
            await using var app = WithProviderSettings(standalone, connectionString);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var settings = new ProviderSettings(app.Services.GetRequiredService<IDocumentStore>(), configuration,
                NullLogger<CliSemanticCuratorAdvisor>.Instance)
            {
                DefaultExecutable = _ => "/usr/bin/false",
                Discover = (provider, _, _) =>
                {
                    Assert.Equal("agy", provider);
                    return Task.FromResult(ModelCatalog.Unsupported);
                }
            };
            foreach (var role in new[] { "curator", "tags", "verifier" })
            {
                var section = role != "verifier" ? "SemanticCurator" : "Verifier";
                configuration[$"{section}:Enabled"] = "false";
                configuration[$"{section}:AllowedProviders"] = "agy,codex";
                configuration[$"{section}:ClaudePublicModels"] = "";
                var primary = new ProviderRequest("claude", "sonnet");
                var alternate = new ProviderRequest("agy", null, "claude", "sonnet");
                Assert.False(await settings.SaveAsync(role, primary, default));
                Assert.False(await settings.SaveAsync(role, alternate, default));
                configuration[$"{section}:AllowedProviders"] = "agy,claude";
                Assert.False(await settings.SaveAsync(role, primary, default));
                Assert.True(await settings.SaveAsync(role, new("claude"), default));
                configuration[$"{section}:ClaudePublicModels"] = "sonnet,sonnet,--invalid,/private";
                Assert.True(await settings.SaveAsync(role, primary, default));

                async Task<JsonElement> Status() => JsonSerializer.SerializeToElement(
                    await settings.DescribeAsync(role, default, pickerOpen: true), JsonSerializerOptions.Web);
                async Task<bool> Active() => role != "verifier"
                    ? await settings.CuratorAsync(default, tags: role == "tags") is not null
                    : (await settings.VerifierAsync(default)).Route?.Current.Available == true;

                Assert.False(await Active());
                var status = await Status();
                Assert.Contains("unverified", status.GetRawText());
                Assert.Equal("[\"sonnet\"]", status.GetProperty("models").GetProperty("claude").GetRawText());
                configuration[$"{section}:Enabled"] = "true";
                Assert.True(await Active());
                configuration[$"{section}:ClaudePublicModels"] = "";
                Assert.False(await Active());
                Assert.True((await Status()).GetProperty("modelHidden").GetBoolean());
                configuration[$"{section}:ClaudePublicModels"] = "sonnet";
                Assert.True(await settings.SaveAsync(role, alternate, default));
                Assert.False((await Status()).GetProperty("stale").GetBoolean());
                configuration[$"{section}:AllowedProviders"] = "agy";
                Assert.True((await Status()).GetProperty("stale").GetBoolean());
                Assert.True(await Active());
                Assert.False(await settings.SaveAsync(role, alternate, default));
            }
        });
    }
}
