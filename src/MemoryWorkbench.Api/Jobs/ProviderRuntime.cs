using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MemoryWorkbench.Core;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace MemoryWorkbench.Api.Jobs;

internal static class ProviderRuntime
{
    // Do not search the current directory or run shell shims. Use the service's PATH on Windows.
    internal static string DefaultExecutable(string provider) => OperatingSystem.IsWindows()
        ? WindowsExecutable.Find(provider, Environment.GetEnvironmentVariable("PATH") ?? "")
        : $"/usr/bin/{provider}";

    internal static bool Installed(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            return false;
        if (OperatingSystem.IsWindows())
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        // X_OK includes ACLs and noexec mounts. Linux AT_EACCESS checks the service's effective identity.
        return OperatingSystem.IsLinux() ? FileAccessAt(-100, path, 1, 0x200) == 0 : Access(path, 1) == 0;
    }

    [DllImport("libc", EntryPoint = "faccessat")]
    private static extern int FileAccessAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode, int flags);

    [DllImport("libc", EntryPoint = "access")]
    private static extern int Access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    internal static bool FitsWindowsCommandLine(ProcessStartInfo info)
    {
        // Allow for quotes, separators, escaping and the terminating NUL.
        long length = info.FileName.Length + 3;
        foreach (var argument in info.ArgumentList)
            length += 3L + argument.Length + argument.Count(c => c is '"' or '\\');
        return length <= 32767;
    }

    internal static void ResetEnvironment(ProcessStartInfo info)
    {
        info.Environment.Clear();
        if (OperatingSystem.IsWindows())
        {
            info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            info.Environment["PATH"] = Environment.SystemDirectory;
            foreach (var name in new[] { "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                info.Environment[name] = info.WorkingDirectory;
        }
        else
            info.Environment["PATH"] = "/usr/bin:/bin";
    }

    internal static void ConfigureAgy(ProcessStartInfo info)
    {
        ResetEnvironment(info);
        foreach (var name in new[] { "HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "TMPDIR" })
            info.Environment[name] = info.WorkingDirectory;
        foreach (var name in new[] { "AGY_ADC_AUTH", "GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_API_KEY", "GEMINI_API_KEY" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                info.Environment[name] = value;
    }

    internal static void ConfigureCopilot(ProcessStartInfo info)
    {
        ResetEnvironment(info);
        foreach (var name in new[] { "HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME",
            "TMPDIR", "COPILOT_HOME", "COPILOT_CACHE_HOME" })
            info.Environment[name] = info.WorkingDirectory;
        info.Environment["COPILOT_DISABLE_LOGIN_SHELL_ENV"] = "1";
        info.Environment["COPILOT_DISABLE_KEYTAR"] = "1";
        foreach (var name in new[] { "COPILOT_GITHUB_TOKEN", "COPILOT_GH_HOST", "GH_TOKEN", "GITHUB_TOKEN", "GH_HOST" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                info.Environment[name] = value;
    }
}

internal sealed partial record ModelCatalog(string[] Models, string Discovery, string? Unavailable = null)
{
    internal bool Listed(string? model) => model is null || Models.Contains(model);

    internal static readonly ModelCatalog Deferred = new([], "Open Providers to check sign-in and models.", "Discovery deferred.");
    internal static readonly ModelCatalog Unsupported = new([],
        "Model discovery failed or is unsupported. Sign-in unverified. Only Provider default is available.");
    internal static readonly ModelCatalog SignedOut = new([], "Model discovery unavailable.", "Not signed in for this service.");

    internal const int MaximumModels = 512;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static ModelCatalog FromPublicIds(IEnumerable<string> models)
    {
        var ids = models.Distinct(StringComparer.Ordinal).Take(MaximumModels + 1).Order(StringComparer.Ordinal).ToArray();
        return ids.Length > MaximumModels ? Unsupported
            : new(ids, ids.Length == 0 ? "No selectable public models returned. Only Provider default is available."
                : "Discovered for the service login.");
    }

    // Never return arbitrary deployment names, BYOK identifiers, display names or diagnostics.
    [GeneratedRegex(@"\A(?:(?:gpt|gemini)-[0-9]+(?:\.[0-9]+)*|claude-(?:opus|sonnet|haiku)-[0-9]+(?:\.[0-9]+)*|o[0-9]+)(?:-(?:astra|sol|terra|luna|mini|nano|pro|flash|lite|preview|codex|max|fast|thinking|chat|[0-9]{2,4}))*\z", RegexOptions.CultureInvariant)]
    internal static partial Regex PublicId();
}

internal static class CopilotDiscovery
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    internal static async Task<ModelCatalog> DiscoverAsync(string executable, CancellationToken token,
        IReadOnlyCollection<string>? additionalPublicIds = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Timeout);
        DirectoryInfo? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("mwb-models-");
            var info = new ProcessStartInfo(executable) { WorkingDirectory = directory.FullName };
            ProviderRuntime.ConfigureCopilot(info);
            var connection = RuntimeConnection.ForSpawnedStdio(executable,
                ["--no-bash-env", "--disable-builtin-mcps", "--no-custom-instructions", "--no-auto-update", "--sync-session=off", "--log-level=none"]);
            connection.WorkingDirectory = connection.BaseDirectory = directory.FullName;
            connection.Environment = info.Environment.ToDictionary(pair => pair.Key, pair => pair.Value!);
            await using var client = new CopilotClient(new CopilotClientOptions
            {
                Mode = CopilotClientMode.Empty,
                Runtime = connection
            });
            try
            {
                await client.StartAsync(deadline.Token);
                if (!(await client.GetAuthStatusAsync(deadline.Token)).IsAuthenticated)
                    return ModelCatalog.SignedOut;
                var models = await client.ListModelsAsync(deadline.Token);
                return ModelCatalog.FromPublicIds(models.Where(model => IsPublic(model, additionalPublicIds)).Select(model => model.Id));
            }
            finally
            {
                await client.ForceStopAsync();
            }
        }
        catch (Exception)
        {
            // SDK errors can include credentials, CLI output or private paths.
            token.ThrowIfCancellationRequested();
            return ModelCatalog.Unsupported;
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

#pragma warning disable MCPSDK001 // Native provider attribution is experimental in SDK 2.0.
    private static bool IsPublic(Model model, IReadOnlyCollection<string>? additionalPublicIds) =>
        model.Id is { Length: > 0 and <= 80 } && (ModelCatalog.PublicId().IsMatch(model.Id)
            || additionalPublicIds?.Contains(model.Id) == true && char.IsAsciiLetter(model.Id[0])
                && model.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
        && model.CustomModel is null && model.Utility != true
        && (model.Provider is null || model.Provider.Kind == ModelProviderKind.Copilot)
        && (model.Policy is null || model.Policy.State == ModelPolicyState.Enabled);
#pragma warning restore MCPSDK001
}
