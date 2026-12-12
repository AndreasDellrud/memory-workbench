namespace MemoryWorkbench.Persistence;

// One document per role. No executable, arguments, credentials or grants.
public sealed record ProviderPreference(
    string Id, string Provider, string? Model, string? FallbackProvider, string? FallbackModel);
