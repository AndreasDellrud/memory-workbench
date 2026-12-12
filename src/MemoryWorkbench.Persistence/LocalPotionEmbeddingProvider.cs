using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace MemoryWorkbench.Persistence;

public interface ILocalEmbeddingProvider
{
    /// <summary>Encodes one batch in input order. Returns null when embeddings are unavailable.</summary>
    Task<float[][]?> EncodeAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}

public sealed class LocalPotionEmbeddingProvider(string pythonExecutable, string modelDirectory) : ILocalEmbeddingProvider
{
    private const int Dimensions = 256;
    private const int MaximumBatchSize = 33;
    private const int MaximumTextLength = 1200;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim BatchSlot = new(1, 1);
    private const string EncodeScript = """
        import json
        import sys
        from pathlib import Path

        from model2vec import StaticModel
        from safetensors import safe_open
        from tokenizers import Tokenizer

        texts = json.load(sys.stdin)
        directory = Path(sys.argv[1])
        config = json.loads((directory / "config.json").read_text(encoding="utf-8"))
        with safe_open(directory / "model.safetensors", framework="numpy") as tensors:
            vectors = tensors.get_tensor("embeddings")
            model = StaticModel(
                vectors=vectors,
                tokenizer=Tokenizer.from_file(str(directory / "tokenizer.json")),
                config=config,
                normalize=True,
                max_length=512,
            )
            result = model.encode(texts, use_multiprocessing=False)
        if result.shape != (len(texts), 256):
            raise ValueError("Unexpected embedding dimensions")
        sys.stdout.buffer.write(result.astype("<f4").tobytes())
        """;

    public async Task<float[][]?> EncodeAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (texts.Count is < 1 or > MaximumBatchSize || texts.Any(text => text.Length > MaximumTextLength)
            || !Path.IsPathFullyQualified(pythonExecutable) || !File.Exists(pythonExecutable)
            || !Path.IsPathFullyQualified(modelDirectory) || !Directory.Exists(modelDirectory)
            || !BatchSlot.Wait(0, cancellationToken))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            var result = await RunAsync(texts, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            BatchSlot.Release();
        }
    }

    private async Task<float[][]?> RunAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(pythonExecutable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-I");
        startInfo.ArgumentList.Add("-B");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(EncodeScript);
        startInfo.ArgumentList.Add(modelDirectory);
        startInfo.Environment.Clear();
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            startInfo.Environment["SystemRoot"] = systemRoot;
        startInfo.Environment["HF_HUB_OFFLINE"] = "1";
        startInfo.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        startInfo.Environment["TOKENIZERS_PARALLELISM"] = "false";
        startInfo.Environment["OPENBLAS_NUM_THREADS"] = "1";

        using var process = Process.Start(startInfo);
        if (process is null) return null;
        using var stopOnCancellation = cancellationToken.UnsafeRegister(
            static state => StopWorker((Process)state!), process);

        var bytes = new byte[texts.Count * Dimensions * sizeof(float)];
        var output = process.StandardOutput.BaseStream;
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
        try
        {
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, texts, cancellationToken: cancellationToken);
            process.StandardInput.Close();
            await output.ReadExactlyAsync(bytes, cancellationToken);
            if (await output.ReadAsync(new byte[1], cancellationToken) != 0) return null;
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0) return null;

            var rows = new float[texts.Count][];
            var offset = 0;
            for (var index = 0; index < rows.Length; index++)
            {
                var row = new float[Dimensions];
                for (var dimension = 0; dimension < row.Length; dimension++)
                {
                    var value = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset));
                    if (!float.IsFinite(value)) return null;
                    row[dimension] = value;
                    offset += sizeof(float);
                }
                rows[index] = row;
            }
            return rows;
        }
        finally
        {
            StopWorker(process);
            try
            {
                await stderr.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The worker has been stopped and the pipe is closing.
            }
        }
    }

    private static void StopWorker(Process process)
    {
        try
        {
            // Windows virtual environments can launch the interpreter through a redirector.
            if (!process.HasExited) process.Kill(entireProcessTree: OperatingSystem.IsWindows());
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Cleanup can race with processes exiting. The drain also observes the batch deadline.
        }
    }
}
