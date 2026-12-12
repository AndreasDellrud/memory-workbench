using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace MemoryWorkbench.Persistence;

public interface ILocalEmbeddingProvider
{
    /// <summary>Encodes one batch in input order. Returns null when embeddings are unavailable.</summary>
    Task<float[][]?> EncodeAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken, string? snapshotKey = null);
    Task<float?> AnswerabilityAsync(string query, string summary, CancellationToken cancellationToken);

}

public sealed class LocalEmbeddingProvider(string pythonExecutable, string modelDirectory) : ILocalEmbeddingProvider, IDisposable
{
    private const int Dimensions = 384;
    private static readonly TimeSpan BatchBudget = TimeSpan.FromMilliseconds(195);
    private static readonly string Script = LoadScript();
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private Task<Process?>? worker;
    private long retryAfter;
    private bool disposed;
    private string? lastSnapshotKey;
    private float[][]? lastSummaryVectors;

    public Task<float[][]?> EncodeAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken, string? snapshotKey = null) =>
        RunAsync(texts, snapshotKey, verify: false, cancellationToken);

    public async Task<float?> AnswerabilityAsync(string query, string summary, CancellationToken cancellationToken)
    {
        var result = await RunAsync([query, summary], null, verify: true, cancellationToken);
        return result?[0][0];
    }

    private async Task<float[][]?> RunAsync(IReadOnlyList<string> texts, string? snapshotKey, bool verify, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (texts.Count is < 1 or > 33 || texts.Any(text => text.Length > 1200)
            || !slot.Wait(0, cancellationToken))
            return null;

        var exchangeOwnsSlot = false;
        try
        {
            if (disposed || Environment.TickCount64 < retryAfter) return null;
            if (worker is null)
            {
                if (!Path.IsPathFullyQualified(pythonExecutable) || !File.Exists(pythonExecutable)
                    || !Path.IsPathFullyQualified(modelDirectory) || !Directory.Exists(modelDirectory))
                    return null;
                // Startup never blocks a recall. Later requests reuse the validated model.
                worker = Task.Run(() => StartWorkerAsync(lifetime.Token));
                return null;
            }
            if (!worker.IsCompleted) return null;
            var process = await worker;
            if (process is null)
            {
                Invalidate(null);
                return null;
            }

            exchangeOwnsSlot = true;
            var exchange = ExchangeAsync(process, texts, snapshotKey, verify);
            try
            {
                return await exchange.WaitAsync(BatchBudget, cancellationToken);
            }
            catch (TimeoutException)
            {
                // A slow frame may still finish. Keep the initialized worker and its slot
                // until the frame is drained or the independent hard timeout terminates it.
                return null;
            }
        }
        finally
        {
            if (!exchangeOwnsSlot) slot.Release();
        }
    }

    private async Task<float[][]?> ExchangeAsync(Process process, IReadOnlyList<string> texts, string? snapshotKey,
        bool verify)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
        try
        {
            using var stop = timeout.Token.UnsafeRegister(static value => Kill((Process)value!), process);
            var input = process.StandardInput.BaseStream;
            var reuse = snapshotKey is not null && snapshotKey == lastSnapshotKey && lastSummaryVectors?.Length == texts.Count - 1;
            IReadOnlyList<string> batch = reuse ? [texts[0]] : texts;
            var requestId = Guid.NewGuid().ToString("N");
            await JsonSerializer.SerializeAsync(input, new { requestId, texts = batch, verify }, cancellationToken: timeout.Token);
            await input.WriteAsync("\n"u8.ToArray(), timeout.Token);
            await input.FlushAsync(timeout.Token);
            var dimensions = verify ? 1 : Dimensions;
            var rowCount = verify ? 1 : batch.Count;
            var bytes = new byte[rowCount * dimensions * sizeof(float)];
            var output = process.StandardOutput.BaseStream;
            var header = new byte[36];
            await output.ReadExactlyAsync(header, timeout.Token);
            if (System.Text.Encoding.ASCII.GetString(header, 0, 32) != requestId ||
                BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32)) != bytes.Length)
                throw new InvalidDataException("Unexpected local model frame.");
            await output.ReadExactlyAsync(bytes, timeout.Token);
            var trailer = new byte[1];
            await output.ReadExactlyAsync(trailer, timeout.Token);
            if (trailer[0] != '\n') throw new InvalidDataException("Incomplete local model frame.");
            var rows = new float[rowCount][];
            for (var i = 0; i < rows.Length; i++)
            {
                var row = new float[dimensions];
                for (var j = 0; j < dimensions; j++)
                    row[j] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan((i * dimensions + j) * sizeof(float)));
                if (row.Any(value => !float.IsFinite(value)))
                    throw new InvalidDataException("Invalid local model output.");
                rows[i] = row;
            }
            timeout.Token.ThrowIfCancellationRequested();
            if (verify) return rows;
            if (reuse) return [rows[0], .. lastSummaryVectors!];
            lastSnapshotKey = snapshotKey;
            lastSummaryVectors = snapshotKey is null ? null : rows[1..];
            return rows;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            Invalidate(process);
            return null;
        }
        finally
        {
            slot.Release();
        }
    }

    private void Invalidate(Process? process)
    {
        if (process is not null) Stop(process);
        worker = null;
        lastSnapshotKey = null;
        lastSummaryVectors = null;
        retryAfter = Environment.TickCount64 + 1000;
    }

    private static string LoadScript()
    {
        using var stream = typeof(LocalEmbeddingProvider).Assembly.GetManifestResourceStream(
            "MemoryWorkbench.Persistence.embedding_worker.py")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private async Task<Process?> StartWorkerAsync(CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(pythonExecutable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-I", "-B", "-c", Script, modelDirectory })
            info.ArgumentList.Add(argument);
        info.Environment.Clear();
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            info.Environment["SystemRoot"] = systemRoot;
        info.Environment["HF_HUB_OFFLINE"] = "1";
        info.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        info.Environment["OPENBLAS_NUM_THREADS"] = "1";
        info.Environment["TOKENIZERS_PARALLELISM"] = "false";
        Process? process = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            process = Process.Start(info);
            if (process is null) return null;
            _ = DrainErrorsAsync(process.StandardError.BaseStream);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var stop = timeout.Token.UnsafeRegister(static value => Kill((Process)value!), process);
            var ready = new byte[1];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(ready, timeout.Token);
            if (ready[0] != 'R') return null;
            var started = process;
            process = null;
            return started;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or Win32Exception or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (process is not null) Stop(process);
        }
    }

    private static async Task DrainErrorsAsync(Stream stream)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: OperatingSystem.IsWindows());
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
    }

    private static void Stop(Process process)
    {
        Kill(process);
        process.Dispose();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        slot.Wait();
        try
        {
            if (disposed) return;
            disposed = true;
            if (worker?.GetAwaiter().GetResult() is { } process) Stop(process);
        }
        finally
        {
            slot.Release();
        }
    }
}
