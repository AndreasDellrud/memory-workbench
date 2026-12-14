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

    private static readonly string[] Supported = ["copilot", "agy", "codex"];
    internal Func<string, string> DefaultExecutable { get; init; } = ProviderRuntime.DefaultExecutable;
    internal Func<string, CancellationToken, Task<ModelCatalog>>? Discover { get; init; }

    private sealed record Runtime(string Id, string Executable, ModelCatalog Catalog)
    {
        public bool Available => Catalog.Unavailable is null;
        public bool Listed(string? model) => model is null || Catalog.Models.Contains(model);
        public bool Accepts(string? model) => Available && Listed(model);
    }

    private sealed record Selection(ProviderPreference Choice, bool Saved, Dictionary<string, Runtime> Providers)
    {
        public Runtime? Primary => Providers.GetValueOrDefault(Choice.Provider);
        public Runtime? Alternate => Providers.GetValueOrDefault(Choice.FallbackProvider ?? "");
        // Existing local models for providers without discovery remain service-only.
        public bool Valid => Primary is { Available: true } runtime
            && (!Saved && runtime.Id != "copilot" || runtime.Listed(Choice.Model));
        public bool ValidFallback => Choice.FallbackProvider is null ? Choice.FallbackModel is null
            : Choice.FallbackProvider != Choice.Provider && Alternate?.Accepts(Choice.FallbackModel) == true;
    }

    private static string Section(string role) => role == "curator" ? "SemanticCurator" : "Verifier";

    private string[] Allowed(string role) => role == "curator"
        ? ProviderPolicy.ReadAllowed(configuration.GetSection("SemanticCurator"), SemanticCuratorOptions.DefaultAllowedProviders)
        : CliRepositoryVerificationAdvisor.AllowedProviders(configuration.GetSection("Verifier"));

    private async Task<Runtime> ResolveAsync(string role, string provider, CancellationToken token, bool discover = true)
    {
        token.ThrowIfCancellationRequested();
        var section = configuration.GetSection(Section(role));
        var original = section["Provider"] ?? (role == "curator" ? "agy" : "");
        var path = section["Executable"]?.Trim();
        if (!original.Trim().Equals(provider, StringComparison.OrdinalIgnoreCase)
            || path is null || role == "curator" && path.Length == 0)
            path = section[$"Executables:{provider}"]?.Trim() ?? DefaultExecutable(provider);

        if (!ProviderRuntime.Installed(path))
            return new(provider, path, new([], "", $"Not installed or invalid executable. Check {Section(role)}:Executable or {Section(role)}:Executables:{provider}."));
        if (provider == "copilot")
        {
            if (!discover)
                return new(provider, path, ModelCatalog.Deferred);
            var publicIds = section["CopilotPublicModels"]?.Split(',', StringSplitOptions.TrimEntries);
            var catalog = Discover is null ? await CopilotDiscovery.DiscoverAsync(path, token, publicIds) : await Discover(path, token);
            return new(provider, path, catalog);
        }

        if (provider == "codex" && !string.IsNullOrEmpty(section["CodexAuthFile"])
            && (!CodexAdvisorProcess.SubscriptionAvailable(path, section["CodexAuthFile"]) || !ProviderRuntime.Installed("/usr/bin/bwrap")))
            return new(provider, path, new([], "", $"Subscription unavailable. Check {Section(role)}:CodexAuthFile."));

        string[] models = provider == "codex"
            ? ["gpt-6.3-astra", CodexAdvisorProcess.SubscriptionDefault, "gpt-6.1-sol"]
            : ["gemini-3.1-pro", "gemini-3-flash"];
        return new(provider, path, new(models, "Discovery unsupported. Model list and sign-in unverified."));
    }

    internal async Task<bool> SaveAsync(string role, ProviderRequest request, CancellationToken token)
    {
        var allowed = Allowed(role);
        if (!allowed.Contains(request.Provider) || request.Provider == request.FallbackProvider
            || (request.FallbackProvider is null ? request.FallbackModel is not null : !allowed.Contains(request.FallbackProvider)))
            return false;

        if (!(await ResolveAsync(role, request.Provider, token)).Accepts(request.Model)
            || request.FallbackProvider is { } other && !(await ResolveAsync(role, other, token)).Accepts(request.FallbackModel))
            return false;

        await using var session = store.LightweightSession();
        session.Store(new ProviderPreference(role, request.Provider, request.Model, request.FallbackProvider, request.FallbackModel));
        await session.SaveChangesAsync(token);
        return true;
    }

    private async Task<Selection> LoadAsync(string role, bool dashboard, CancellationToken token, bool discover = true)
    {
        await using var session = store.QuerySession();
        var saved = await session.LoadAsync<ProviderPreference>(role, token);
        var section = configuration.GetSection(Section(role));
        var provider = section["Provider"] ?? (role == "curator" ? "agy" : "");
        var model = section["Model"]?.Trim();
        var choice = saved ?? new(role, provider.Trim().ToLowerInvariant(), string.IsNullOrEmpty(model) ? null : model, null, null);
        var providers = new Dictionary<string, Runtime>();
        foreach (var id in Allowed(role))
            if (dashboard || id == choice.Provider || id == choice.FallbackProvider)
                providers[id] = await ResolveAsync(role, id, token, discover);
        return new(choice, saved is not null, providers);
    }

    internal async Task<object> DescribeAsync(string role, CancellationToken token, bool pickerOpen = false)
    {
        var section = Section(role);
        var enabled = configuration.GetValue<bool>($"{section}:Enabled");
        var selection = await LoadAsync(role, true, token, enabled || pickerOpen);
        var choice = selection.Choice;
        var primary = selection.Primary;
        var invalidPrimary = !selection.Valid && primary?.Catalog != ModelCatalog.Deferred;
        var invalidFallback = !selection.ValidFallback && selection.Alternate?.Catalog != ModelCatalog.Deferred;
        var modelHidden = choice.Model is not null && primary?.Listed(choice.Model) != true;
        var fallbackModelHidden = choice.FallbackModel is not null && selection.Alternate?.Listed(choice.FallbackModel) != true;
        var reasons = new List<string>();
        if (!enabled)
            reasons.Add($"Disabled by {section}:Enabled.");
        if (invalidPrimary)
            reasons.Add(primary is null
                ? !Supported.Contains(choice.Provider) ? "Unknown or unset provider." : $"No valid provider selected. Provider is outside {section}:AllowedProviders."
                : primary.Catalog.Unavailable ?? "Selected model unavailable. Choose a listed model or Provider default.");
        if (invalidFallback)
            reasons.Add("Fallback provider or model unavailable. Only a valid primary can run.");
        var mapped = role == "verifier" ? RepositoryVerifier.MappedScopeCount(configuration) : (int?)null;
        if (mapped == 0)
            reasons.Add("No projects mapped in Verifier:ScopeRepositories.");

        return new
        {
            enabled,
            active = enabled && selection.Valid && mapped != 0,
            provider = Supported.Contains(choice.Provider) ? choice.Provider : null,
            reason = reasons.Count == 0 ? null : string.Join(' ', reasons),
            stale = selection.Saved && (invalidPrimary || invalidFallback),
            executableAvailable = primary is not null && ProviderRuntime.Installed(primary.Executable),
            mappedScopeCount = mapped,
            allowedProviders = selection.Providers.Keys,
            providers = Supported.Select(id => selection.Providers.TryGetValue(id, out var runtime)
                ? new { id, available = runtime.Available, reason = runtime.Catalog.Unavailable, discovery = runtime.Catalog.Discovery }
                : new { id, available = false, reason = (string?)$"Outside {section}:AllowedProviders.", discovery = "" }),
            models = selection.Providers.ToDictionary(entry => entry.Key, entry => entry.Value.Catalog.Models),
            model = modelHidden ? null : choice.Model,
            modelHidden,
            fallbackProvider = Supported.Contains(choice.FallbackProvider) ? choice.FallbackProvider : null,
            fallbackModel = fallbackModelHidden ? null : choice.FallbackModel,
            fallbackModelHidden,
            lastAttempt = attempts.GetValueOrDefault(role)
        };
    }

    private ProviderRoute<T> Route<T>(Selection selection, Func<Runtime, string?, Action, Action, T> create) where T : class
    {
        var choice = selection.Choice;
        var authFile = configuration[$"{Section(choice.Id)}:CodexAuthFile"];
        T Build(Runtime runtime, string? model, bool fallback, Action quota)
        {
            model = CodexAdvisorProcess.EffectiveModel(runtime.Id, model, authFile);
            return create(runtime, model, () =>
            {
                var hidden = !runtime.Listed(model);
                attempts[choice.Id] = new(runtime.Id, hidden ? null : model, hidden, fallback, DateTimeOffset.UtcNow);
            }, quota);
        }

        return new(quota => Build(selection.Primary!, choice.Model, false, quota),
            selection.ValidFallback && selection.Alternate is { } other
                ? quota => Build(other, choice.FallbackModel, true, quota) : null);
    }

    internal async Task<ProviderRoute<ISemanticCuratorAdvisor>?> CuratorAsync(CancellationToken token)
    {
        var options = CliSemanticCuratorAdvisor.ReadOptions(configuration);
        if (!options.Enabled)
            return null;
        var selection = await LoadAsync("curator", false, token);
        if (!selection.Valid)
            return null;
        return Route<ISemanticCuratorAdvisor>(selection, (runtime, model, attempt, quota) =>
            new CliSemanticCuratorAdvisor(options with
            {
                Provider = runtime.Id, Model = model, Executable = runtime.Executable
            }, logger) { OnAttempt = attempt, OnQuota = quota });
    }

    internal async Task<RepositoryVerifier> VerifierAsync(CancellationToken token)
    {
        var selection = configuration.GetValue<bool>("Verifier:Enabled") ? await LoadAsync("verifier", false, token) : null;
        var auth = configuration["Verifier:CodexAuthFile"];
        var timeout = configuration["Verifier:TimeoutSeconds"];
        return new RepositoryVerifier(configuration)
        {
            // An invalid preference must not fall through to the configured advisor.
            UseConfiguredAdvisor = false,
            Route = selection is not { Valid: true } ? null : Route(selection, (runtime, model, attempt, quota) =>
                new CliRepositoryVerificationAdvisor(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Verifier:Provider"] = runtime.Id,
                    ["Verifier:CodexAuthFile"] = auth,
                    ["Verifier:Model"] = model,
                    ["Verifier:Executable"] = runtime.Executable,
                    ["Verifier:AllowedProviders"] = string.Join(',', selection.Providers.Keys),
                    ["Verifier:TimeoutSeconds"] = timeout
                }).Build().GetSection("Verifier")) { OnAttempt = attempt, OnQuota = quota })
        };
    }
}
