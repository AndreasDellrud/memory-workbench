using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MemoryWorkbench.Core;

namespace MemoryWorkbench.Caller;

internal sealed partial class ProjectMap(string checkout, string mapFile,
    IReadOnlyDictionary<string, string>? gitEnvironment = null)
{
    public string Resolve(string? scopeOverride)
    {
        if (!string.IsNullOrEmpty(scopeOverride))
            return ExactProject(scopeOverride);

        var remote = Git("remote");
        if (remote.StartsWith('-'))
            throw new InvalidDataException("Expected one remote.");
        var identity = Identity(Git("remote", "get-url", "--all", remote));

        using var stream = File.OpenRead(mapFile);
        using var map = JsonDocument.Parse(stream, new() { AllowDuplicateProperties = false });
        string? match = null;
        foreach (var entry in map.RootElement.EnumerateObject())
        {
            if (!MapKey().IsMatch(entry.Name))
                throw new InvalidDataException("Invalid remote key.");
            var project = ExactProject(entry.Value.GetString());
            if (entry.Name == identity)
                match = project;
        }
        return match ?? throw new InvalidDataException("Unmapped remote.");
    }

    private static string ExactProject(string? key)
    {
        if (key is null || key.Any(char.IsControl))
            throw new InvalidDataException("Invalid project.");
        return MemoryScope.ParseExact(key, MemoryScopeKind.Project).Key;
    }

    // Deliberately narrow grammar. Never let a URI parser collapse dot segments,
    // decode an escaped slash, or treat a Windows drive as an SSH hostname.
    private const string Host = @"[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*";
    private const string Segment = @"(?!\.{1,2}(?:/|\z))[a-zA-Z0-9._-]+";
    private const string Repo = Segment + "(?:/" + Segment + ")+";

    [GeneratedRegex(@"\A" + Host + "/" + Repo + @"\z")]
    private static partial Regex MapKey();

    [GeneratedRegex(@"\A(?:(?<scheme>https|ssh)://(?:[^/@?#\s\\]+@)?(?<host>" + Host + @")(?::(?<port>[0-9]+))?/|(?:[a-z0-9._-]+@)?(?<host>" + Host + @"):)(?<path>" + Repo + @")/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoteUrl();

    public static string Identity(string url)
    {
        var match = RemoteUrl().Match(url);
        var host = match.Groups["host"].Value.ToLowerInvariant();
        var path = match.Groups["path"].Value;
        var scheme = match.Groups["scheme"].Value.ToLowerInvariant();
        var port = match.Groups["port"].Value;
        if (!match.Success || url.Any(c => !char.IsAscii(c) || char.IsControl(c))
            || (scheme == "" && host.Length == 1)
            || (port != "" && port != (scheme == "ssh" ? "22" : "443")))
            throw new InvalidDataException("Unsupported remote.");
        if (path.EndsWith(".git", StringComparison.Ordinal))
            path = path[..^4];
        var key = host + "/" + path;
        if (!MapKey().IsMatch(key))
            throw new InvalidDataException("Invalid repository path.");
        return key;
    }

    private string Git(params string[] arguments)
    {
        var git = OperatingSystem.IsWindows()
            ? WindowsExecutable.Find("git", Environment.GetEnvironmentVariable("PATH") ?? "")
            : "git";
        if (git.Length == 0)
            throw new InvalidDataException("Git unavailable.");
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = checkout,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (gitEnvironment is not null)
        {
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            foreach (var (key, value) in gitEnvironment)
                start.Environment[key] = value;
        }
        // Ignore inherited repository selection and Git tracing. Keep normal user URL rewrites.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_TRACE", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        foreach (var key in new[] { "GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE",
            "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_NAMESPACE", "MWB_MCP_TOKEN" })
            start.Environment.Remove(key);
        using var process = Process.Start(start)!;
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginErrorReadLine();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !output.EndsWith('\n') || output.Length == 1)
            throw new InvalidDataException("Git lookup failed.");
        // Git for Windows can also write LF to a pipe. Never trim URL data.
        var line = OperatingSystem.IsWindows() && output.EndsWith("\r\n", StringComparison.Ordinal)
            ? output[..^2] : output[..^1];
        if (line.Length == 0 || line.Any(char.IsControl))
            throw new InvalidDataException("Expected one Git result.");
        return line;
    }
}
