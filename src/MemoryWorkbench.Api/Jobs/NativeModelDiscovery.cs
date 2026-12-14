using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MemoryWorkbench.Api.Jobs;

internal static partial class NativeModelDiscovery
{
    // Match public model families only. Never publish arbitrary account-specific names or CLI output.
    [GeneratedRegex(@"\Agemini-[0-9]+(?:\.[0-9]+)*(?:-(?:carbon|neon|hydrogen|high|medium|low|pro|flash|lite|preview|thinking|fast|[0-9]{2,4}))*\z")]
    private static partial Regex Gemini();

    internal static async Task<ModelCatalog> DiscoverAsync(string provider, string executable, string? authFile,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ModelCatalog.Timeout);
        DirectoryInfo? directory = null;
        try
        {
            token.ThrowIfCancellationRequested();
            directory = Directory.CreateTempSubdirectory("mwb-models-");
            var info = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory.FullName, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true)
            };
            if (provider == "codex")
                CodexAdvisorProcess.Configure(info, null, authFile, discovery: true);
            else
            {
                ProviderRuntime.ConfigureAgy(info);
                info.Environment["NO_COLOR"] = "1";
                info.ArgumentList.Add("models");
            }

            using var child = Process.Start(info)!;
            var diagnostics = DrainAsync(child.StandardError.BaseStream, deadline.Token);
            try
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                if (provider == "codex")
                {
                    if (!await ReadCodexAsync(child, ids, deadline.Token))
                        return ModelCatalog.SignedOut;
                }
                else
                {
                    child.StandardInput.Close();
                    await foreach (var line in Lines(child.StandardOutput, deadline.Token))
                    {
                        var tab = line.IndexOf('\t');
                        if (tab is > 0 and <= 80 && !line.AsSpan(tab + 1).Trim().IsEmpty && Gemini().IsMatch(line[..tab]))
                            ids.Add(line[..tab]);
                        if (ids.Count > ModelCatalog.MaximumModels)
                            return ModelCatalog.Unsupported;
                    }
                    await child.WaitForExitAsync(deadline.Token);
                    await diagnostics;
                    if (child.ExitCode != 0)
                        return ModelCatalog.Unsupported;
                }
                deadline.Token.ThrowIfCancellationRequested();
                return ids.Count == 0 ? ModelCatalog.Unsupported
                    : ModelCatalog.FromPublicIds(ids);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(500);
                }
                deadline.Cancel();
                await diagnostics;
            }
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return ModelCatalog.Unsupported;
        }
        finally
        {
            try { directory?.Delete(true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task DrainAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[4096];
        try
        {
            // Discard diagnostics in constant space, bounded by the same probe deadline.
            while (await stream.ReadAsync(buffer, token) != 0)
                token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static async IAsyncEnumerable<string> Lines(StreamReader reader, [EnumeratorCancellation] CancellationToken token)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        var remaining = 2 * 1024 * 1024;
        while (await reader.ReadAsync(buffer.AsMemory(), token) is > 0 and var count)
        {
            token.ThrowIfCancellationRequested();
            if ((remaining -= count) < 0)
                throw new InvalidDataException();
            for (var index = 0; index < count; index++)
            {
                if (buffer[index] == '\n')
                {
                    yield return line.ToString().TrimEnd('\r');
                    line.Clear();
                }
                else
                    line.Append(buffer[index]);
            }
        }
        if (line.Length > 0)
            yield return line.ToString();
    }

    private static async Task<bool> ReadCodexAsync(Process child, HashSet<string> ids, CancellationToken token)
    {
        await using var lines = Lines(child.StandardOutput, token).GetAsyncEnumerator();
        var id = 0;
        async Task Send(object message) =>
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

        async Task<JsonElement> Request(string method, object parameters)
        {
            await Send(new { id = ++id, method, @params = parameters });
            while (await lines.MoveNextAsync())
            {
                var response = JsonSerializer.Deserialize<JsonElement>(lines.Current, StrictJson);
                if (response.TryGetProperty("id", out var value) && value.GetInt32() == id)
                    return response.GetProperty("result");
            }
            throw new EndOfStreamException();
        }

        await Request("initialize", new { clientInfo = new { name = "memory_workbench", version = "1.0" },
            capabilities = new { experimentalApi = false } });
        await Send(new { method = "initialized", @params = new { } });
        var account = (await Request("account/read", new { refreshToken = false })).GetProperty("account");
        if (account.ValueKind != JsonValueKind.Object || account.GetProperty("type").GetString() != "chatgpt")
            return false;

        var hiddenIds = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < 16; page++)
        {
            var result = await Request("model/list", new { cursor, limit = 20, includeHidden = false });
            foreach (var entry in result.GetProperty("data").EnumerateArray())
            {
                if (entry.GetProperty("model").GetString() is not { Length: <= 80 } model
                    || !(model.StartsWith("gpt-", StringComparison.Ordinal) || model.StartsWith('o'))
                    || !ModelCatalog.PublicId().IsMatch(model))
                    continue;
                if (entry.TryGetProperty("hidden", out var hidden) && hidden.ValueKind != JsonValueKind.False)
                {
                    hiddenIds.Add(model);
                    ids.Remove(model);
                }
                else if (!hiddenIds.Contains(model))
                    ids.Add(model);
                if (ids.Count + hiddenIds.Count > ModelCatalog.MaximumModels)
                    throw new InvalidDataException();
            }
            if (!result.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null)
                return true;
            cursor = next.GetString();
            if (cursor is not { Length: > 0 and <= 1024 } || !cursors.Add(cursor))
                break;
        }
        throw new InvalidDataException();
    }

    private static readonly JsonSerializerOptions StrictJson = new() { AllowDuplicateProperties = false };
}
