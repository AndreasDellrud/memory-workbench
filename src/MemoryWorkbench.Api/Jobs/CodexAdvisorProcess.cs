using System.Diagnostics;
using System.Text.Json;

namespace MemoryWorkbench.Api.Jobs;

internal static class CodexAdvisorProcess
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal const string SubscriptionDefault = "gpt-6.2-sol";

    internal static string? EffectiveModel(string? provider, string? model, string? authFile, bool tagging = false) =>
        provider == "codex" && !string.IsNullOrEmpty(authFile) && string.IsNullOrWhiteSpace(model)
            ? tagging ? "gpt-6-luna" : SubscriptionDefault : model;

    internal static bool SubscriptionAvailable(string executable, string? authFile)
    {
        if (string.IsNullOrEmpty(authFile))
            return true;
        try
        {
            if (!OperatingSystem.IsLinux() || executable != "/usr/bin/codex"
                || !Path.IsPathFullyQualified(authFile) || Path.GetFileName(authFile) != "auth.json"
                || !File.Exists(authFile) || File.ResolveLinkTarget(authFile, false) is not null
                || File.GetUnixFileMode(authFile) is not (UnixFileMode.UserRead or OwnerReadWrite))
                return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void Configure(ProcessStartInfo info, string? model, string? authFile, bool discovery = false)
    {
        void Add(params string[] args)
        {
            foreach (var argument in args)
                info.ArgumentList.Add(argument);
        }

        ProviderRuntime.ResetEnvironment(info);
        var home = info.WorkingDirectory;
        if (!string.IsNullOrEmpty(authFile))
        {
            // Only the system CLI may receive a subscription mount. Never fall back to the host home.
            if (!SubscriptionAvailable(info.FileName, authFile))
                throw new InvalidOperationException("Unavailable Codex subscription configuration.");

            home = "/work";
            info.FileName = "/usr/bin/bwrap";
            Add("--die-with-parent", "--unshare-pid", "--new-session",
                "--ro-bind", "/usr", "/usr", "--symlink", "usr/bin", "/bin",
                "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib", "/lib64",
                "--dev", "/dev", "--proc", "/proc");
            foreach (var path in new[] { "/etc/ssl/certs/ca-certificates.crt", "/etc/resolv.conf", "/etc/hosts" })
                Add("--ro-bind", path, path);
            Add("--tmpfs", home, "--tmpfs", "/codex", "--ro-bind", authFile, "/codex/auth.json");
            if (!discovery)
            {
                // Bundled and remote model metadata can enable code mode and subagents even when
                // the corresponding CLI features are disabled. Supply only a text model.
                model = string.IsNullOrWhiteSpace(model) ? SubscriptionDefault : model;
                var catalog = Path.Combine(info.WorkingDirectory, "models.json");
                File.WriteAllText(catalog, $$"""
                    {"models":[{
                      "slug":{{JsonSerializer.Serialize(model)}},"display_name":"Advisor","shell_type":"disabled",
                      "supported_reasoning_levels":[],"visibility":"list","supported_in_api":true,
                      "support_verbosity":false,"priority":1,"base_instructions":"Respond with JSON only. No tools.",
                      "truncation_policy":{"mode":"tokens","limit":10000},"experimental_supported_tools":[]
                    }]}
                    """);

                Add("--ro-bind", catalog, "/codex/models.json");
            }
            Add("--chdir", home, "--", "/usr/bin/codex");
            if (!discovery)
                Add("-c", "model_catalog_json=\"/codex/models.json\"");
            // A disposable client must never rotate or revoke the shared login.
            info.Environment["CODEX_REFRESH_TOKEN_URL_OVERRIDE"] = "disabled:";
            info.Environment["CODEX_REVOKE_TOKEN_URL_OVERRIDE"] = "disabled:";
        }

        foreach (var name in new[] { "HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "TMPDIR" })
            info.Environment[name] = home;
        info.Environment["CODEX_HOME"] = string.IsNullOrEmpty(authFile) ? home : "/codex";

        if (discovery)
        {
            Add("app-server", "--strict-config", "-c", "approval_policy=never",
                "-c", "sandbox_mode=read-only", "-c", "shell_environment_policy.inherit=none");
            return;
        }

        Add("exec", "--ephemeral", "--ignore-user-config", "--ignore-rules", "--skip-git-repo-check",
            "--sandbox", "read-only", "--color", "never", "-c", "approval_policy=never",
            "-c", "forced_login_method=chatgpt", "-c", "web_search=\"disabled\"",
            "-c", "shell_environment_policy.inherit=none", "-c", "tools.experimental_request_user_input.enabled=false",
            "-c", "tools.update_plan.enabled=false", "--enable", "skip_host_skill_discovery");
        foreach (var feature in new[] { "shell_tool", "unified_exec", "shell_snapshot", "hooks", "plugins",
            "skill_mcp_dependency_install", "apps", "multi_agent", "image_generation", "view_image",
            "browser_use", "computer_use", "goals", "sleep_tool" })
            Add("--disable", feature);
        if (!string.IsNullOrWhiteSpace(model))
            Add($"--model={model}");
        Add("-");
    }
}
