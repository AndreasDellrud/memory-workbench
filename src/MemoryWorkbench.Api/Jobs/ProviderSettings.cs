using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;

namespace MemoryWorkbench.Api.Jobs;

internal static class ProviderPolicy
{
    internal static string[] ReadAllowed(IConfigurationSection options, string defaults)
    {
        var list = options.GetSection("AllowedProviders");
        var entries = list.GetChildren().Select(entry => entry.Value?.Trim()).ToArray();
        if (entries.Length == 0)
        {
            // An explicitly empty array has a key but no value or children.
            var specified = options.GetChildren().Any(child => child.Key.Equals(list.Key, StringComparison.OrdinalIgnoreCase));
            entries = (list.Value ?? (specified ? "" : defaults))
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        return entries.Select(entry => entry?.ToLowerInvariant()).OfType<string>()
            .Where(entry => entry is "agy" or "codex" or "copilot").Distinct().ToArray();
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProviderRequest(
    string Provider, string? Model = null, string? FallbackProvider = null, string? FallbackModel = null);

internal sealed record ProviderAttempt(string Provider, string? Model, bool ModelHidden,
    bool FallbackUsed, DateTimeOffset AttemptedAtUtc);

/// <summary>Mutable only within a single job. Once quota is exhausted, stay on the alternate for later batches.</summary>
internal sealed class ProviderRoute<T>(Func<Action, T> primary, Func<Action, T>? alternate) where T : class
{
    private bool exhausted;
    private T? current;
    public T Current => current ??= primary(() => exhausted = true);

    public async Task<TResult> RunAsync<TResult>(Func<T, Task<TResult>> invoke, CancellationToken token)
    {
        var result = await invoke(Current);
        if (!exhausted || alternate is null)
            return result;

        token.ThrowIfCancellationRequested();
        exhausted = false;
        current = alternate(() => { });
        return await invoke(current);
    }
}

public sealed class ProviderSettings(IDocumentStore store, IConfiguration configuration,
    ILogger<CliSemanticCuratorAdvisor> logger)
{
    private readonly ConcurrentDictionary<string, ProviderAttempt> attempts = new();

    // Public model IDs only. Never infer choices from a local CLI profile or expose an arbitrary configured model.
    private static readonly Dictionary<string, string[]> Models = new()
    {
        ["codex"] = ["gpt-6.3-astra", CodexAdvisorProcess.SubscriptionDefault, "gpt-6.1-sol"],
        ["agy"] = ["gemini-3.1-pro", "gemini-3-flash"],
        ["copilot"] = ["gpt-5.4", "claude-sonnet-4.6"]
    };

    private IReadOnlyList<string> Allowed(string role) => role == "curator"
        ? CliSemanticCuratorAdvisor.ReadOptions(configuration).GetStatus().AllowedProviders
        : CliRepositoryVerificationAdvisor.AllowedProviders(configuration.GetSection("Verifier"));

    private static bool Valid(ProviderPreference value, IReadOnlyList<string> allowed)
    {
        bool Permitted(string provider, string? model) =>
            allowed.Contains(provider) && (model is null || Models[provider].Contains(model));

        return Permitted(value.Provider, value.Model)
            && (value.FallbackProvider is null ? value.FallbackModel is null
                : value.FallbackProvider != value.Provider && Permitted(value.FallbackProvider, value.FallbackModel));
    }

    internal async Task<bool> SaveAsync(string role, ProviderRequest request, CancellationToken token)
    {
        var value = new ProviderPreference(role, request.Provider, request.Model, request.FallbackProvider, request.FallbackModel);
        if (!Valid(value, Allowed(role)))
            return false;

        await using var session = store.LightweightSession();
        session.Store(value);
        await session.SaveChangesAsync(token);
        return true;
    }

    private async Task<ProviderPreference> LoadAsync(string role, CancellationToken token)
    {
        await using var session = store.QuerySession();
        var saved = await session.LoadAsync<ProviderPreference>(role, token);
        if (saved is not null)
        {
            var allowed = Allowed(role);
            if (Valid(saved, allowed))
                return saved;

            // Revoking the alternate must never redirect the primary to a different provider.
            var primary = saved with { FallbackProvider = null, FallbackModel = null };
            return Valid(primary, allowed) ? primary : new(role, "", null, null, null);
        }

        var section = configuration.GetSection(role == "curator" ? "SemanticCurator" : "Verifier");
        var provider = section["Provider"] ?? (role == "curator" ? "agy" : "");
        var model = section["Model"]?.Trim();
        return new(role, provider.Trim().ToLowerInvariant(), string.IsNullOrEmpty(model) ? null : model, null, null);
    }

    // The legacy executable override belongs exclusively to its configured provider.
    internal Func<string, string> DefaultExecutable { get; init; } = provider => $"/usr/bin/{provider}";

    private string Executable(string role, string provider)
    {
        var section = configuration.GetSection(role == "curator" ? "SemanticCurator" : "Verifier");
        var original = section["Provider"] ?? (role == "curator" ? "agy" : "");
        var path = section["Executable"]?.Trim();
        return original.Trim().Equals(provider, StringComparison.OrdinalIgnoreCase)
            && path is not null && (role == "verifier" || path.Length > 0) ? path : DefaultExecutable(provider);
    }

    private SemanticCuratorOptions CuratorOptions(string provider, string? model) =>
        CliSemanticCuratorAdvisor.ReadOptions(configuration) with
        {
            Provider = provider, Model = model, Executable = Executable("curator", provider)
        };

    private IConfigurationSection VerifierOptions(string provider, string? model) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Verifier:Provider"] = provider,
            ["Verifier:CodexAuthFile"] = configuration["Verifier:CodexAuthFile"],
            ["Verifier:Model"] = model,
            ["Verifier:Executable"] = Executable("verifier", provider),
            ["Verifier:AllowedProviders"] = string.Join(',', Allowed("verifier")),
            ["Verifier:TimeoutSeconds"] = configuration["Verifier:TimeoutSeconds"]
        }).Build().GetSection("Verifier");

    private static bool Hidden(string provider, string? model) =>
        model is not null && (!Models.TryGetValue(provider, out var models) || !models.Contains(model));

    internal async Task<object> DescribeAsync(string role, CancellationToken token)
    {
        var choice = await LoadAsync(role, token);
        var allowed = Allowed(role);
        var curator = role == "curator" ? CuratorOptions(choice.Provider, choice.Model).GetStatus() : null;
        var verifier = role == "verifier" ? new RepositoryVerifier(configuration).Status : null;
        var cli = verifier is null ? null : new CliRepositoryVerificationAdvisor(VerifierOptions(choice.Provider, choice.Model));
        var modelHidden = Hidden(choice.Provider, choice.Model);
        return new
        {
            enabled = curator?.Enabled ?? verifier!.Enabled,
            active = curator?.Active ?? (verifier!.Enabled && cli!.Available),
            provider = curator?.Provider ?? cli?.Provider,
            reason = choice.Provider.Length == 0
                ? "No valid provider selected. Choose an allowed provider and model."
                : curator?.Reason,
            executableAvailable = curator is null ? cli!.Available : curator.Active && File.Exists(Executable(role, choice.Provider)),
            mappedScopeCount = verifier?.MappedScopeCount,
            allowedProviders = allowed,
            models = allowed.ToDictionary(provider => provider, provider => Models[provider]),
            model = modelHidden ? null : choice.Model,
            modelHidden,
            choice.FallbackProvider,
            choice.FallbackModel,
            lastAttempt = attempts.GetValueOrDefault(role)
        };
    }

    private ProviderRoute<T> Route<T>(ProviderPreference choice, Func<string, string?, Action, Action, T> create) where T : class
    {
        T Build(string provider, string? model, bool fallback, Action quota)
        {
            var section = choice.Id == "curator" ? "SemanticCurator" : "Verifier";
            model = CodexAdvisorProcess.EffectiveModel(provider, model, configuration[$"{section}:CodexAuthFile"]);
            return create(provider, model, () =>
            {
                var hidden = Hidden(provider, model);
                attempts[choice.Id] = new(provider, hidden ? null : model, hidden, fallback, DateTimeOffset.UtcNow);
            }, quota);
        }

        return new(quota => Build(choice.Provider, choice.Model, false, quota),
            choice.FallbackProvider is { } other ? quota => Build(other, choice.FallbackModel, true, quota) : null);
    }

    internal async Task<ProviderRoute<ISemanticCuratorAdvisor>?> CuratorAsync(CancellationToken token)
    {
        var choice = await LoadAsync("curator", token);
        if (!CuratorOptions(choice.Provider, choice.Model).GetStatus().Active)
            return null;
        return Route<ISemanticCuratorAdvisor>(choice, (provider, model, attempt, quota) =>
            new CliSemanticCuratorAdvisor(CuratorOptions(provider, model), logger)
            {
                OnAttempt = attempt, OnQuota = quota
            });
    }

    internal async Task<RepositoryVerifier> VerifierAsync(CancellationToken token)
    {
        var choice = await LoadAsync("verifier", token);
        return new RepositoryVerifier(configuration)
        {
            Route = Route(choice, (provider, model, attempt, quota) =>
                new CliRepositoryVerificationAdvisor(VerifierOptions(provider, model))
                {
                    OnAttempt = attempt, OnQuota = quota
                })
        };
    }
}
